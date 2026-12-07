using System.Security.Claims;
using AxilRep.Application.Admin;
using AxilRep.Application.Files;

namespace AxilRep.Api.Files;

/// <summary>Upload and download of files (receipts, invoices, decks, photos). Any signed-in user may upload; reading is limited to the uploader and the holders of the permission that goes with the kind of file.</summary>
public static class FileEndpoints
{
    private static FileCaller Caller(ClaimsPrincipal u) => new(Guid.TryParse(u.FindFirstValue("sub"), out var id) ? id : Guid.Empty, u.FindAll("permission").Select(c => c.Value).ToList());

    private static IResult Result<T>(AdminResult<T> r) => r.Succeeded ? Results.Ok(r.Value) : r.Error switch
    {
        AdminError.NotFound => Results.NotFound(new { error = r.Message }),
        AdminError.Conflict => Results.Conflict(new { error = r.Message }),
        AdminError.Forbidden => Results.Json(new { error = r.Message }, statusCode: StatusCodes.Status403Forbidden),
        _ => Results.BadRequest(new { error = r.Message })
    };

    public static void MapFileEndpoints(this WebApplication app)
    {
        var g = app.MapGroup("/files").WithTags("Files").RequireAuthorization();
        g.MapPost("", async (HttpContext http, FileService svc, FileStorageOptions options, ClaimsPrincipal me, CancellationToken ct) =>
        {
            http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>()?.MaxRequestBodySize = options.MaxBytes + 64 * 1024;
            if (!http.Request.HasFormContentType) return Results.BadRequest(new { error = "Send the file as multipart form data (fields: kind, file)." });
            IFormCollection form;
            try { form = await http.Request.ReadFormAsync(ct); }
            catch (Exception ex) when (ex is InvalidDataException or BadHttpRequestException or IOException) { return Results.BadRequest(new { error = "The upload could not be read or is too large." }); }
            var file = form.Files.Count == 1 ? form.Files[0] : null;
            if (file is null) return Results.BadRequest(new { error = "Send exactly one file." });
            await using var s = file.OpenReadStream();
            var res = await svc.UploadAsync(form["kind"].ToString(), file.FileName, file.ContentType, file.Length, s, Caller(me), ct);
            return res.Succeeded ? Results.Created($"/files/{res.Value!.Id}", res.Value) : Result(res);
        }).DisableAntiforgery();
        g.MapGet("/{id:guid}", async (Guid id, FileService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.GetAsync(id, Caller(me), ct)));
        g.MapGet("/{id:guid}/content", async (Guid id, FileService svc, ClaimsPrincipal me, HttpContext http, CancellationToken ct) =>
        {
            var res = await svc.DownloadAsync(id, Caller(me), ct);
            if (!res.Succeeded) return Result(res);
            var d = res.Value!;
            // the file is shown only as a download and never run as a page: the stored type is sent as is with nosniff
            http.Response.Headers["X-Content-Type-Options"] = "nosniff";
            http.Response.Headers["Content-Security-Policy"] = "default-src 'none'; sandbox";
            return Results.File(d.Content, d.ContentType, d.FileName, enableRangeProcessing: true);
        });
    }
}
