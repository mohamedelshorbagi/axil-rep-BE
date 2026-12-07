using System.Security.Claims;
using AxilRep.Api.Admin;
using AxilRep.Api.Auth;
using AxilRep.Api.Orders;
using AxilRep.Application.Admin;
using AxilRep.Application.Points;

namespace AxilRep.Api.Points;

/// <summary>A pharmacy's points and supplier invoices, and the manager's review of both. Module "offers" (Offers and points).</summary>
public static class PointsEndpoints
{
    public const string PointsManage = "points.manage";

    private static PointsCaller Caller(ClaimsPrincipal u) => new(
        Guid.TryParse(u.FindFirstValue("sub"), out var id) ? id : Guid.Empty,
        u.HasClaim("permission", OrderEndpoints.PlaceForPharmacy), u.HasClaim("permission", PointsManage),
        u.FindAll(JwtTokenIssuer.ScopeClaim).Select(c => c.Value).ToList());

    private static string? Ip(HttpContext h) => h.Connection.RemoteIpAddress?.ToString();

    private static IResult Result<T>(AdminResult<T> r) => r.Succeeded ? Results.Ok(r.Value) : r.Error switch
    {
        AdminError.NotFound => Results.NotFound(new { error = r.Message }),
        AdminError.Conflict => Results.Conflict(new { error = r.Message }),
        AdminError.Forbidden => Results.Json(new { error = r.Message }, statusCode: StatusCodes.Status403Forbidden),
        _ => Results.BadRequest(new { error = r.Message })
    };

    public static void MapPointsEndpoints(this WebApplication app)
    {
        var g = app.MapGroup("/points").WithTags("Points").RequireAuthorization().RequireModule("offers");
        g.MapGet("", async (Guid? pharmacyId, PointsService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.SummaryAsync(pharmacyId, Caller(me), ct)));
        g.MapGet("/ledger", async (Guid? pharmacyId, int? skip, int? take, PointsService svc, ClaimsPrincipal me, CancellationToken ct) =>
            Result(await svc.LedgerAsync(pharmacyId, skip ?? 0, take ?? 20, Caller(me), ct)));
        g.MapPost("/adjust", async (AdjustPointsRequest r, PointsService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) => Result(await svc.AdjustAsync(r, Caller(me), Ip(h), ct)))
            .RequireAuthorization($"perm:{PointsManage}");
        g.MapPost("/expire", async (PointsService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) => Result(await svc.ExpireDueAsync(Caller(me), Ip(h), ct)))
            .RequireAuthorization($"perm:{PointsManage}");

        var inv = app.MapGroup("/invoices").WithTags("Supplier invoices").RequireAuthorization().RequireModule("offers");
        inv.MapPost("", async (SubmitInvoiceRequest r, PointsService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
        {
            var res = await svc.SubmitInvoiceAsync(r, Caller(me), Ip(h), ct);
            return res.Succeeded ? Results.Created($"/invoices/{res.Value!.Id}", res.Value) : Result(res);
        });
        inv.MapGet("", async (Guid? pharmacyId, string? status, int? skip, int? take, PointsService svc, ClaimsPrincipal me, CancellationToken ct) =>
            Result(await svc.ListInvoicesAsync(new InvoiceQuery(pharmacyId, status, skip ?? 0, take ?? 20), Caller(me), false, ct)));
        inv.MapGet("/{id:guid}", async (Guid id, PointsService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.GetInvoiceAsync(id, Caller(me), false, ct)));

        var desk = app.MapGroup("/desk/invoices").WithTags("Supplier invoices").RequireAuthorization($"perm:{PointsManage}").RequireModule("offers");
        desk.MapGet("", async (string? status, int? skip, int? take, PointsService svc, ClaimsPrincipal me, CancellationToken ct) =>
            Result(await svc.ListInvoicesAsync(new InvoiceQuery(null, status, skip ?? 0, take ?? 20), Caller(me), true, ct)));
        desk.MapGet("/{id:guid}", async (Guid id, PointsService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.GetInvoiceAsync(id, Caller(me), true, ct)));
        desk.MapPost("/{id:guid}/decision", async (Guid id, DecideInvoiceRequest r, PointsService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            Result(await svc.DecideInvoiceAsync(id, r, Caller(me), Ip(h), ct)));
    }
}
