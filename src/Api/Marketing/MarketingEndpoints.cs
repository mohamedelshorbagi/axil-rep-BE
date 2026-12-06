using System.Security.Claims;
using AxilRep.Api.Admin;
using AxilRep.Api.Auth;
using AxilRep.Application.Admin;
using AxilRep.Application.Marketing;

namespace AxilRep.Api.Marketing;

public static class MarketingEndpoints
{
    private const string Module = "marketing";
    public const string Request = "marketing.request", Manage = "marketing.manage";

    private static MarketingCaller Caller(ClaimsPrincipal u) => new(
        Guid.TryParse(u.FindFirstValue("sub"), out var id) ? id : Guid.Empty,
        u.HasClaim("permission", Manage),
        u.FindAll(JwtTokenIssuer.ScopeClaim).Select(c => c.Value).ToList());

    private static string? Ip(HttpContext h) => h.Connection.RemoteIpAddress?.ToString();

    private static IResult Result<T>(AdminResult<T> r) => r.Succeeded ? Results.Ok(r.Value) : r.Error switch
    {
        AdminError.NotFound => Results.NotFound(new { error = r.Message }),
        AdminError.Conflict => Results.Conflict(new { error = r.Message }),
        AdminError.Forbidden => Results.Json(new { error = r.Message }, statusCode: StatusCodes.Status403Forbidden),
        _ => Results.BadRequest(new { error = r.Message })
    };

    public static void MapMarketingEndpoints(this WebApplication app)
    {
        var g = app.MapGroup("/marketing").WithTags("Marketing").RequireAuthorization().RequireModule(Module);

        // reps (marketing.request) work on their own requests; managers (marketing.manage) see and decide those of their areas
        var any = g.MapGroup("").RequireAuthorization(p => p.RequireAssertion(c => c.User.HasClaim("permission", Request) || c.User.HasClaim("permission", Manage)));
        any.MapGet("/requests", async (string? status, Guid? doctorId, Guid? repId, int? skip, int? take, MarketingService svc, ClaimsPrincipal me, CancellationToken ct) =>
            Result(await svc.ListAsync(new MarketingQuery(status, doctorId, repId, skip ?? 0, take ?? 20), Caller(me), ct)));
        any.MapGet("/requests/{id:guid}", async (Guid id, MarketingService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.GetAsync(id, Caller(me), ct)));
        any.MapGet("/requests/{id:guid}/spend", async (Guid id, MarketingService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.SpendsAsync(id, Caller(me), ct)));

        var rep = g.MapGroup("").RequireAuthorization($"perm:{Request}");
        rep.MapPost("/requests", async (MarketingRequestInput r, MarketingService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
        {
            var res = await svc.CreateAsync(r, Caller(me), Ip(h), ct);
            return res.Succeeded ? Results.Created($"/marketing/requests/{res.Value!.Id}", res.Value) : Result(res);
        });
        rep.MapPost("/requests/{id:guid}/cancel", async (Guid id, MarketingService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) => Result(await svc.CancelAsync(id, Caller(me), Ip(h), ct)));
        rep.MapPost("/requests/{id:guid}/spend", async (Guid id, SpendInput r, MarketingService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            Result(await svc.AddSpendAsync(id, r, Caller(me), Ip(h), ct)));

        var mgr = g.MapGroup("").RequireAuthorization($"perm:{Manage}");
        mgr.MapPost("/requests/{id:guid}/decision", async (Guid id, DecideRequest r, MarketingService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            Result(await svc.DecideAsync(id, r, Caller(me), Ip(h), ct)));
        mgr.MapPost("/sales/preview", async (List<SalesUploadRow> rows, MarketingService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.PreviewSalesAsync(rows, Caller(me), ct)));
        mgr.MapPost("/sales", async (List<SalesUploadRow> rows, MarketingService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            Result(await svc.ImportSalesAsync(rows, Caller(me), Ip(h), ct)));
        mgr.MapGet("/roi", async (string? from, string? to, Guid? repId, MarketingService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.RoiAsync(from, to, repId, Caller(me), ct)));
    }
}
