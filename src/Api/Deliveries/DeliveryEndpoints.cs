using System.Security.Claims;
using AxilRep.Api.Admin;
using AxilRep.Api.Auth;
using AxilRep.Application.Admin;
using AxilRep.Application.Deliveries;

namespace AxilRep.Api.Deliveries;

/// <summary>Deliveries of dispatched orders: the sales rep's list, GPS check-in, proof-of-delivery photos and marking delivered; and the supervisor's monitoring list. Module "orders".</summary>
public static class DeliveryEndpoints
{
    public const string Perform = "deliveries.perform", View = "deliveries.view";

    private static DeliveryCaller Caller(ClaimsPrincipal u) => new(
        Guid.TryParse(u.FindFirstValue("sub"), out var id) ? id : Guid.Empty, u.HasClaim("permission", Perform), u.HasClaim("permission", View),
        u.FindAll(JwtTokenIssuer.ScopeClaim).Select(c => c.Value).ToList());

    private static string? Ip(HttpContext h) => h.Connection.RemoteIpAddress?.ToString();

    private static IResult Result<T>(AdminResult<T> r) => r.Succeeded ? Results.Ok(r.Value) : r.Error switch
    {
        AdminError.NotFound => Results.NotFound(new { error = r.Message }),
        AdminError.Conflict => Results.Conflict(new { error = r.Message }),
        AdminError.Forbidden => Results.Json(new { error = r.Message }, statusCode: StatusCodes.Status403Forbidden),
        _ => Results.BadRequest(new { error = r.Message })
    };

    public static void MapDeliveryEndpoints(this WebApplication app)
    {
        var any = app.MapGroup("/deliveries").WithTags("Deliveries").RequireModule("orders")
            .RequireAuthorization(p => p.RequireAssertion(c => c.User.HasClaim("permission", Perform) || c.User.HasClaim("permission", View)));
        any.MapGet("", async (string? status, Guid? repId, long? orderNo, DateOnly? from, DateOnly? to, bool? flagged, int? skip, int? take, DeliveryService svc, ClaimsPrincipal me, CancellationToken ct) =>
            Result(await svc.ListAsync(new DeliveryQuery(status, repId, orderNo, from, to, flagged ?? false, skip ?? 0, take ?? 20), Caller(me), ct)));
        any.MapGet("/{id:guid}", async (Guid id, DeliveryService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.GetAsync(id, Caller(me), ct)));

        var rep = app.MapGroup("/deliveries").WithTags("Deliveries").RequireModule("orders").RequireAuthorization($"perm:{Perform}");
        // 201 for a new check-in, 200 with the stored one when the same client check-in id is sent again
        rep.MapPost("/{id:guid}/check-in", async (Guid id, DeliveryCheckInInput i, DeliveryService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
        {
            var res = await svc.CheckInAsync(id, i, Caller(me), Ip(h), ct);
            if (!res.Succeeded) return Result(res);
            return res.Value!.Replayed ? Results.Ok(res.Value.CheckIn) : Results.Created($"/deliveries/{id}", res.Value.CheckIn);
        });
        rep.MapPost("/{id:guid}/photos", async (Guid id, PhotoInput p, DeliveryService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
        {
            var res = await svc.AddPhotoAsync(id, p, Caller(me), Ip(h), ct);
            return res.Succeeded ? Results.Created($"/deliveries/{id}", res.Value) : Result(res);
        });
        rep.MapPost("/{id:guid}/deliver", async (Guid id, DeliverInput i, DeliveryService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) => Result(await svc.DeliverAsync(id, i, Caller(me), Ip(h), ct)));
    }
}
