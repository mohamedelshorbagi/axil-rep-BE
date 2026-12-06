using System.Security.Claims;
using AxilRep.Api.Admin;
using AxilRep.Api.Auth;
using AxilRep.Api.Orders;
using AxilRep.Application.Admin;
using AxilRep.Application.Returns;

namespace AxilRep.Api.Returns;

public static class ReturnEndpoints
{
    private static ReturnCaller Caller(ClaimsPrincipal u) => new(
        Guid.TryParse(u.FindFirstValue("sub"), out var id) ? id : Guid.Empty,
        u.HasClaim("permission", OrderEndpoints.PlaceForPharmacy),
        u.FindAll(JwtTokenIssuer.ScopeClaim).Select(c => c.Value).ToList());

    private static string? Ip(HttpContext h) => h.Connection.RemoteIpAddress?.ToString();

    private static IResult Result<T>(AdminResult<T> r) => r.Succeeded ? Results.Ok(r.Value) : r.Error switch
    {
        AdminError.NotFound => Results.NotFound(new { error = r.Message }),
        AdminError.Conflict => Results.Conflict(new { error = r.Message }),
        AdminError.Forbidden => Results.Json(new { error = r.Message }, statusCode: StatusCodes.Status403Forbidden),
        _ => Results.BadRequest(new { error = r.Message })
    };

    public static void MapReturnEndpoints(this WebApplication app)
    {
        // the pharmacy's own returns (staff with orders.place_for_pharmacy pass pharmacyId)
        var g = app.MapGroup("/returns").WithTags("Returns").RequireAuthorization().RequireModule("orders");
        g.MapPost("", async (SubmitReturnRequest r, ReturnService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
        {
            var res = await svc.SubmitAsync(r, Caller(me), Ip(h), ct);
            return res.Succeeded ? Results.Created($"/returns/{res.Value!.Id}", res.Value) : Result(res);
        });
        g.MapGet("", async (Guid? pharmacyId, string? status, int? skip, int? take, ReturnService svc, ClaimsPrincipal me, CancellationToken ct) =>
            Result(await svc.ListAsync(new ReturnQuery(pharmacyId, status, skip ?? 0, take ?? 20), Caller(me), false, ct)));
        g.MapGet("/{id:guid}", async (Guid id, ReturnService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.GetAsync(id, Caller(me), false, ct)));

        // tele sales: the queue and the decision, inside the caller's areas
        var desk = app.MapGroup("/desk/returns").WithTags("Returns").RequireAuthorization($"perm:{OrderEndpoints.Desk}").RequireModule("orders");
        desk.MapGet("", async (Guid? pharmacyId, string? status, int? skip, int? take, ReturnService svc, ClaimsPrincipal me, CancellationToken ct) =>
            Result(await svc.ListAsync(new ReturnQuery(pharmacyId, status, skip ?? 0, take ?? 20), Caller(me), true, ct)));
        desk.MapGet("/{id:guid}", async (Guid id, ReturnService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.GetAsync(id, Caller(me), true, ct)));
        desk.MapPost("/{id:guid}/decision", async (Guid id, DecideReturnRequest r, ReturnService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            Result(await svc.DecideAsync(id, r, Caller(me), Ip(h), ct)));

        // warehouse: goods arrive
        var wh = app.MapGroup("/warehouse/returns").WithTags("Returns").RequireAuthorization($"perm:inventory.manage").RequireModule("warehouse");
        wh.MapGet("", async (string? status, int? skip, int? take, ReturnService svc, ClaimsPrincipal me, CancellationToken ct) =>
            Result(await svc.ListAsync(new ReturnQuery(null, status ?? ReturnStatus.Approved, skip ?? 0, take ?? 20), Caller(me) with { Scopes = ["global"] }, true, ct)));
        wh.MapGet("/{id:guid}", async (Guid id, ReturnService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.GetAsync(id, Caller(me) with { Scopes = ["global"] }, true, ct)));
        wh.MapPost("/{id:guid}/receive", async (Guid id, ReceiveReturnRequest r, ReturnService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            Result(await svc.ReceiveAsync(id, r, Caller(me), Ip(h), ct)));
    }
}
