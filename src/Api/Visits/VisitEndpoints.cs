using System.Security.Claims;
using AxilRep.Api.Admin;
using AxilRep.Api.Auth;
using AxilRep.Application.Admin;
using AxilRep.Application.Visits;

namespace AxilRep.Api.Visits;

/// <summary>Medical rep visits: check-in, call report, samples, voice notes, completion; and the supervisor's monitoring list. Module "visits".</summary>
public static class VisitEndpoints
{
    public const string Rep = "field.rep", Manage = "field.manage";

    private static VisitCaller Caller(ClaimsPrincipal u) => new(
        Guid.TryParse(u.FindFirstValue("sub"), out var id) ? id : Guid.Empty, u.HasClaim("permission", Rep), u.HasClaim("permission", Manage),
        u.FindAll(JwtTokenIssuer.ScopeClaim).Select(c => c.Value).ToList());

    private static string? Ip(HttpContext h) => h.Connection.RemoteIpAddress?.ToString();

    private static IResult Result<T>(AdminResult<T> r) => r.Succeeded ? Results.Ok(r.Value) : r.Error switch
    {
        AdminError.NotFound => Results.NotFound(new { error = r.Message }),
        AdminError.Conflict => Results.Conflict(new { error = r.Message }),
        AdminError.Forbidden => Results.Json(new { error = r.Message }, statusCode: StatusCodes.Status403Forbidden),
        _ => Results.BadRequest(new { error = r.Message })
    };

    public static void MapVisitEndpoints(this WebApplication app)
    {
        var any = app.MapGroup("/visits").WithTags("Visits").RequireModule("visits")
            .RequireAuthorization(p => p.RequireAssertion(c => c.User.HasClaim("permission", Rep) || c.User.HasClaim("permission", Manage)));
        any.MapGet("", async (string? status, Guid? repId, Guid? doctorId, Guid? pharmacyId, DateOnly? from, DateOnly? to, bool? flagged, int? skip, int? take, VisitService svc, ClaimsPrincipal me, CancellationToken ct) =>
            Result(await svc.ListAsync(new VisitQuery(status, repId, doctorId, pharmacyId, from, to, flagged ?? false, skip ?? 0, take ?? 20), Caller(me), ct)));
        any.MapGet("/{id:guid}", async (Guid id, VisitService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.GetAsync(id, Caller(me), ct)));
        any.MapGet("/{id:guid}/presentations", async (Guid id, VisitService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.PresentationsAsync(id, Caller(me), ct)));

        var rep = app.MapGroup("/visits").WithTags("Visits").RequireModule("visits").RequireAuthorization($"perm:{Rep}");
        // 201 for a new visit, 200 with the stored one when the same client visit id is sent again
        rep.MapPost("", async (CheckInInput i, VisitService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
        {
            var res = await svc.CheckInAsync(i, Caller(me), Ip(h), ct);
            if (!res.Succeeded) return Result(res);
            return res.Value!.Replayed ? Results.Ok(res.Value.Visit) : Results.Created($"/visits/{res.Value.Visit.Id}", res.Value.Visit);
        });
        rep.MapPut("/{id:guid}/report", async (Guid id, ReportInput r, VisitService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) => Result(await svc.SaveReportAsync(id, r, Caller(me), Ip(h), ct)));
        rep.MapPost("/{id:guid}/samples", async (Guid id, SamplesInput s, VisitService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) => Result(await svc.AddSamplesAsync(id, s, Caller(me), Ip(h), ct)));
        rep.MapPost("/{id:guid}/voice-notes", async (Guid id, VoiceNoteInput n, VisitService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) => Result(await svc.AddVoiceNoteAsync(id, n, Caller(me), Ip(h), ct)));
        rep.MapPost("/{id:guid}/complete", async (Guid id, CompleteInput c, VisitService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) => Result(await svc.CompleteAsync(id, c, Caller(me), Ip(h), ct)));
    }
}
