using System.Security.Claims;
using AxilRep.Api.Admin;
using AxilRep.Api.Auth;
using AxilRep.Application.Admin;
using AxilRep.Application.Samples;

namespace AxilRep.Api.Samples;

/// <summary>Samples held by reps. Module "visits".</summary>
public static class SampleEndpoints
{
    public const string SamplesManage = "samples.manage";

    private static SampleCaller Caller(ClaimsPrincipal u) => new(
        Guid.TryParse(u.FindFirstValue("sub"), out var id) ? id : Guid.Empty, u.HasClaim("permission", SamplesManage),
        u.FindAll(JwtTokenIssuer.ScopeClaim).Select(c => c.Value).ToList());

    private static string? Ip(HttpContext h) => h.Connection.RemoteIpAddress?.ToString();

    private static IResult Result<T>(AdminResult<T> r) => r.Succeeded ? Results.Ok(r.Value) : r.Error switch
    {
        AdminError.NotFound => Results.NotFound(new { error = r.Message }),
        AdminError.Conflict => Results.Conflict(new { error = r.Message }),
        AdminError.Forbidden => Results.Json(new { error = r.Message }, statusCode: StatusCodes.Status403Forbidden),
        _ => Results.BadRequest(new { error = r.Message })
    };

    public static void MapSampleEndpoints(this WebApplication app)
    {
        var g = app.MapGroup("/samples").WithTags("Samples").RequireAuthorization().RequireModule("visits");
        g.MapGet("", async (Guid? repId, SampleService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.BalancesAsync(repId, Caller(me), ct)));
        g.MapGet("/movements", async (Guid? repId, Guid? productId, int? skip, int? take, SampleService svc, ClaimsPrincipal me, CancellationToken ct) =>
            Result(await svc.MovementsAsync(repId, productId, skip ?? 0, take ?? 20, Caller(me), ct)));
        g.MapPost("/returns", async (ReturnSamplesRequest r, SampleService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) => Result(await svc.ReturnAsync(r, Caller(me), Ip(h), ct)));
        g.MapPost("/allocations", async (AllocateRequest r, SampleService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) => Result(await svc.AllocateAsync(r, Caller(me), Ip(h), ct)))
            .RequireAuthorization($"perm:{SamplesManage}");
        g.MapPost("/adjustments", async (AdjustSamplesRequest r, SampleService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) => Result(await svc.AdjustAsync(r, Caller(me), Ip(h), ct)))
            .RequireAuthorization($"perm:{SamplesManage}");
    }
}
