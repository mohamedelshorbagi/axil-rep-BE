using System.Security.Claims;
using AxilRep.Application.Admin;
using AxilRep.Application.MasterData;
using AxilRep.Application.Registrations;
using Microsoft.AspNetCore.Http.Features;

namespace AxilRep.Api.Registrations;

public sealed record AcceptRequest(Guid? PharmacyId, string? NewCode);
public sealed record RejectRequest(string? Reason, bool SendSms);
public sealed record PublicArea(Guid Id, string Code, string NameEn, string NameAr);

public static class RegistrationEndpoints
{
    public const string RateLimitPolicy = "registration";
    private const long MaxRequestBytes = 30L * 1024 * 1024;
    private static Guid Actor(ClaimsPrincipal u) => Guid.TryParse(u.FindFirstValue("sub"), out var id) ? id : Guid.Empty;
    private static string? Ip(HttpContext h) => h.Connection.RemoteIpAddress?.ToString();

    private static IResult Fail(AdminError e, string message) => e switch
    {
        AdminError.NotFound => Results.NotFound(new { error = message }),
        AdminError.Conflict => Results.Conflict(new { error = message }),
        _ => Results.BadRequest(new { error = message })
    };

    private static string? Field(IFormCollection f, string key) => f.TryGetValue(key, out var v) ? v.ToString() : null;
    private static decimal? Number(IFormCollection f, string key) =>
        decimal.TryParse(Field(f, key), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null;

    public static void MapRegistrationEndpoints(this WebApplication app)
    {
        // ---- public: a pharmacy applies and checks its own request. Anonymous, so rate limited per IP and strictly validated. ----
        var pub = app.MapGroup("/public/registrations").WithTags("Registrations").AllowAnonymous().RequireRateLimiting(RateLimitPolicy);

        pub.MapPost("", async (HttpContext http, RegistrationService svc, RegistrationOptions options, CancellationToken ct) =>
        {
            if (!http.Request.HasFormContentType) return Results.BadRequest(new { error = "Send the request as multipart/form-data" });
            if (http.Request.ContentLength is null or > MaxRequestBytes) return Results.BadRequest(new { error = "The request is too large" });
            http.Features.Get<IHttpMaxRequestBodySizeFeature>()?.MaxRequestBodySize = MaxRequestBytes;

            IFormCollection form;
            try { form = await http.Request.ReadFormAsync(ct); }
            catch (InvalidDataException) { return Results.BadRequest(new { error = "The request could not be read" }); }

            var uploads = new List<DocumentUpload>();
            foreach (var file in form.Files)
            {
                var kind = file.Name switch
                {
                    "license" => DocumentKind.License, "commercialRegister" => DocumentKind.CommercialRegister, "taxCard" => DocumentKind.TaxCard,
                    "other" => DocumentKind.Other, _ => null
                };
                if (kind is null) return Results.BadRequest(new { error = $"Unknown file field '{file.Name}'" });
                // the size is checked before the bytes are read into memory
                if (file.Length > options.MaxFileBytes) return Results.BadRequest(new { error = $"A document is larger than {options.MaxFileBytes / (1024 * 1024)} MB" });
                using var ms = new MemoryStream((int)file.Length);
                await file.CopyToAsync(ms, ct);
                uploads.Add(new DocumentUpload(kind, file.FileName, ms.ToArray()));
            }

            var input = new RegistrationInput(Field(form, "phone"), Field(form, "requestedCode"), Field(form, "name"), Field(form, "ownerName"), Field(form, "licenseNo"),
                Field(form, "commercialRegister"), Field(form, "taxNo"), Guid.TryParse(Field(form, "areaId"), out var area) ? area : null, Field(form, "address"),
                Number(form, "latitude"), Number(form, "longitude"));
            var res = await svc.SubmitAsync(input, uploads, Ip(http), ct);
            return res.Succeeded ? Results.Created($"/public/registrations/{res.Value!.Id}", res.Value) : Fail(res.Error!.Value, res.Message!);
        }).DisableAntiforgery();

        // the registration form needs the list of areas before anyone can sign in; only the active areas and only what the form shows
        pub.MapGet("/areas", async (MasterDataService master, CancellationToken ct) =>
            Results.Ok((await master.ListAsync(MasterList.Areas, null, false, ct)).Where(a => a.Active).Select(a => new PublicArea(a.Id, a.Code, a.NameEn, a.NameAr))));

        // the id is not enough: the phone number given at registration must match, so ids alone reveal nothing
        pub.MapGet("/{id:guid}", async (Guid id, string? phone, RegistrationService svc, CancellationToken ct) =>
        {
            var s = await svc.GetStatusAsync(id, phone, ct);
            return s is null ? Results.NotFound() : Results.Ok(s);
        });

        // ---- staff: tele sales and admins review ----------------------------------------------------------------------------------------
        var staff = app.MapGroup("/admin/registrations").WithTags("Registrations").RequireAuthorization("perm:registrations.review");

        staff.MapGet("", async (string? status, string? search, int? skip, int? take, RegistrationService svc, CancellationToken ct) =>
            Results.Ok(await svc.ListAsync(new RegistrationQuery(status, search, skip ?? 0, take ?? 20), ct)));

        staff.MapGet("/{id:guid}", async (Guid id, RegistrationService svc, CancellationToken ct) =>
        {
            var d = await svc.GetDetailAsync(id, ct);
            return d is null ? Results.NotFound() : Results.Ok(d);
        });

        staff.MapGet("/{id:guid}/documents/{documentId:guid}", async (Guid id, Guid documentId, RegistrationService svc, CancellationToken ct) =>
        {
            var doc = await svc.OpenDocumentAsync(id, documentId, ct);
            if (doc is null) return Results.NotFound();
            return Results.File(doc.Value.Content, doc.Value.ContentType, doc.Value.FileName);
        });

        staff.MapPost("/{id:guid}/accept", async (Guid id, AcceptRequest? r, RegistrationService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
        {
            var res = await svc.AcceptAsync(id, new AcceptInput(r?.PharmacyId, r?.NewCode), Actor(me), Ip(h), ct);
            return res.Succeeded ? Results.Ok(res.Value) : Fail(res.Error!.Value, res.Message!);
        });

        staff.MapPost("/{id:guid}/reject", async (Guid id, RejectRequest r, RegistrationService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
        {
            var res = await svc.RejectAsync(id, new RejectInput(r.Reason, r.SendSms), Actor(me), Ip(h), ct);
            return res.Succeeded ? Results.Ok(res.Value) : Fail(res.Error!.Value, res.Message!);
        });
    }
}
