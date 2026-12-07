using System.Security.Claims;
using AxilRep.Api.Admin;
using AxilRep.Application.Admin;
using AxilRep.Application.Decks;

namespace AxilRep.Api.Decks;

/// <summary>The e-detailing library. Module "decks".</summary>
public static class DeckEndpoints
{
    public const string DecksManage = "decks.manage";

    private static DeckCaller Caller(ClaimsPrincipal u) => new(Guid.TryParse(u.FindFirstValue("sub"), out var id) ? id : Guid.Empty, u.HasClaim("permission", DecksManage));
    private static string? Ip(HttpContext h) => h.Connection.RemoteIpAddress?.ToString();

    private static IResult Result<T>(AdminResult<T> r) => r.Succeeded ? Results.Ok(r.Value) : r.Error switch
    {
        AdminError.NotFound => Results.NotFound(new { error = r.Message }),
        AdminError.Conflict => Results.Conflict(new { error = r.Message }),
        AdminError.Forbidden => Results.Json(new { error = r.Message }, statusCode: StatusCodes.Status403Forbidden),
        _ => Results.BadRequest(new { error = r.Message })
    };

    public sealed record UpdateDeckRequest(string? Title, Guid? LineId, bool? Active);

    public static void MapDeckEndpoints(this WebApplication app)
    {
        var g = app.MapGroup("/decks").WithTags("Decks").RequireAuthorization().RequireModule("decks");
        // reps: the offline manifest, the library, and the usage upload
        g.MapGet("/manifest", async (DeckService svc, CancellationToken ct) => Result(await svc.ManifestAsync(ct)));
        g.MapPost("/usage", async (UsageUpload r, DeckService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.UploadUsageAsync(r, Caller(me), ct)));
        g.MapGet("", async (DeckService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.ListAsync(Caller(me), ct)));
        g.MapGet("/{id:guid}", async (Guid id, DeckService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.GetAsync(id, Caller(me), ct)));

        var m = g.MapGroup("").RequireAuthorization($"perm:{DecksManage}");
        m.MapPost("", async (DeckInput r, DeckService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
        {
            var res = await svc.CreateAsync(r, Caller(me), Ip(h), ct);
            return res.Succeeded ? Results.Created($"/decks/{res.Value!.Id}", res.Value) : Result(res);
        });
        m.MapPut("/{id:guid}", async (Guid id, UpdateDeckRequest r, DeckService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            Result(await svc.UpdateAsync(id, new DeckInput(r.Title, r.LineId), r.Active, Caller(me), Ip(h), ct)));
        m.MapPost("/{id:guid}/versions", async (Guid id, NewVersionRequest r, DeckService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
        {
            var res = await svc.AddVersionAsync(id, r, Caller(me), Ip(h), ct);
            return res.Succeeded ? Results.Created($"/decks/versions/{res.Value!.Id}", res.Value) : Result(res);
        });
        m.MapPost("/versions/{versionId:guid}/publish", async (Guid versionId, DeckService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) => Result(await svc.PublishAsync(versionId, Caller(me), Ip(h), ct)));
        m.MapDelete("/versions/{versionId:guid}", async (Guid versionId, DeckService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
        {
            var res = await svc.DeleteDraftAsync(versionId, Caller(me), Ip(h), ct);
            return res.Succeeded ? Results.NoContent() : Result(res);
        });
        m.MapGet("/{id:guid}/usage", async (Guid id, int? version, DateTimeOffset? from, DateTimeOffset? to, DeckService svc, ClaimsPrincipal me, CancellationToken ct) =>
            Result(await svc.UsageAsync(id, version, from, to, Caller(me), ct)));
    }
}
