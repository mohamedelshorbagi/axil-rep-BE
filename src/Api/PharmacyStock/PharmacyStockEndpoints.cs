using System.Security.Claims;
using AxilRep.Api.Admin;
using AxilRep.Api.Auth;
using AxilRep.Application.Admin;
using AxilRep.Application.PharmacyStock;

namespace AxilRep.Api.PharmacyStock;

/// <summary>What the rep finds in pharmacies: stock counts, product availability during a pharmacy visit, and shelf photos. Module "visits".</summary>
public static class PharmacyStockEndpoints
{
    public const string Record = "pharmacy_stock.record", View = "pharmacy_stock.view";

    internal static StockCaller Caller(ClaimsPrincipal u) => new(
        Guid.TryParse(u.FindFirstValue("sub"), out var id) ? id : Guid.Empty, u.HasClaim("permission", Record), u.HasClaim("permission", View),
        u.FindAll(JwtTokenIssuer.ScopeClaim).Select(c => c.Value).ToList());

    private static string? Ip(HttpContext h) => h.Connection.RemoteIpAddress?.ToString();

    private static IResult Result<T>(AdminResult<T> r) => r.Succeeded ? Results.Ok(r.Value) : r.Error switch
    {
        AdminError.NotFound => Results.NotFound(new { error = r.Message }),
        AdminError.Conflict => Results.Conflict(new { error = r.Message }),
        AdminError.Forbidden => Results.Json(new { error = r.Message }, statusCode: StatusCodes.Status403Forbidden),
        _ => Results.BadRequest(new { error = r.Message })
    };

    public static void MapPharmacyStockEndpoints(this WebApplication app)
    {
        var any = app.MapGroup("").WithTags("Pharmacy stock").RequireModule("visits")
            .RequireAuthorization(p => p.RequireAssertion(c => c.User.HasClaim("permission", Record) || c.User.HasClaim("permission", View)));
        any.MapGet("/pharmacy-stock/{pharmacyId:guid}", async (Guid pharmacyId, PharmacyStockService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.LatestAsync(pharmacyId, Caller(me), ct)));
        any.MapGet("/pharmacy-stock/{pharmacyId:guid}/products/{productId:guid}", async (Guid pharmacyId, Guid productId, int? take, PharmacyStockService svc, ClaimsPrincipal me, CancellationToken ct) =>
            Result(await svc.HistoryAsync(pharmacyId, productId, take ?? 50, Caller(me), ct)));
        any.MapGet("/visits/{visitId:guid}/availability", async (Guid visitId, PharmacyStockService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.AvailabilityAsync(visitId, Caller(me), ct)));
        any.MapGet("/visits/{visitId:guid}/photos", async (Guid visitId, PharmacyStockService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.PhotosAsync(visitId, Caller(me), ct)));

        var rec = app.MapGroup("").WithTags("Pharmacy stock").RequireModule("visits").RequireAuthorization($"perm:{Record}");
        rec.MapPost("/pharmacy-stock", async (RecordStockRequest r, PharmacyStockService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) => Result(await svc.RecordAsync(r, Caller(me), Ip(h), ct)));
        rec.MapPut("/visits/{visitId:guid}/availability", async (Guid visitId, SetAvailabilityRequest r, PharmacyStockService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            Result(await svc.SetAvailabilityAsync(visitId, r, Caller(me), Ip(h), ct)));
        rec.MapPost("/visits/{visitId:guid}/photos", async (Guid visitId, VisitPhotoRequest r, PharmacyStockService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
        {
            var res = await svc.AddPhotoAsync(visitId, r, Caller(me), Ip(h), ct);
            return res.Succeeded ? Results.Created($"/visits/{visitId}/photos", res.Value) : Result(res);
        });
    }
}
