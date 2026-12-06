using System.Security.Claims;
using AxilRep.Api.Admin;
using AxilRep.Api.Auth;
using AxilRep.Application.Admin;
using AxilRep.Application.SalesAreas;

namespace AxilRep.Api.SalesAreas;

public static class SalesAreaEndpoints
{
    private const string Module = "orders";
    public const string View = "sales_areas.view", Manage = "sales_areas.manage";

    private static SalesCaller Caller(ClaimsPrincipal u) => new(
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

    public static void MapSalesAreaEndpoints(this WebApplication app)
    {
        var g = app.MapGroup("/sales").WithTags("Sales areas").RequireAuthorization().RequireModule(Module);

        // a tele sales or rep (sales_areas.view) sees only their own pharmacies; a manager (sales_areas.manage) sees the pharmacies of their areas
        var read = g.MapGroup("").RequireAuthorization(p => p.RequireAssertion(c => c.User.HasClaim("permission", View) || c.User.HasClaim("permission", Manage)));
        read.MapGet("/pharmacies", async (string? search, Guid? salesAreaId, Guid? userId, bool? unassigned, int? skip, int? take, SalesAreaService svc, ClaimsPrincipal me, CancellationToken ct) =>
            Result(await svc.ListPharmaciesAsync(new SalesPharmacyQuery(search, salesAreaId, userId, unassigned ?? false, skip ?? 0, take ?? 20), Caller(me), ct)));
        read.MapGet("/areas", async (bool? includeInactive, SalesAreaService svc, CancellationToken ct) => Result(await svc.ListAreasAsync(includeInactive ?? false, ct)));

        var write = g.MapGroup("").RequireAuthorization($"perm:{Manage}");
        write.MapPost("/areas", async (SalesAreaInput r, SalesAreaService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
        {
            var res = await svc.CreateAreaAsync(r, Caller(me).UserId, Ip(h), ct);
            return res.Succeeded ? Results.Created($"/sales/areas/{res.Value!.Id}", res.Value) : Result(res);
        });
        write.MapPut("/areas/{id:guid}", async (Guid id, SalesAreaInput r, SalesAreaService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            Result(await svc.UpdateAreaAsync(id, r, Caller(me).UserId, Ip(h), ct)));
        write.MapGet("/pharmacies/{id:guid}/assignments", async (Guid id, SalesAreaService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.HistoryAsync(id, Caller(me), ct)));
        write.MapPut("/pharmacies/{id:guid}/sales-area", async (Guid id, PharmacySalesAreaRequest r, SalesAreaService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            Result(await svc.SetSalesAreaAsync(id, r.SalesAreaId, Caller(me), Ip(h), ct)));
        write.MapPut("/pharmacies/{id:guid}/{role}", async (Guid id, string role, AssignRequest r, SalesAreaService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            Result(await svc.AssignAsync(id, role, r, Caller(me), Ip(h), ct)));
        write.MapDelete("/pharmacies/{id:guid}/{role}", async (Guid id, string role, string? reason, SalesAreaService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            Result(await svc.UnassignAsync(id, role, new UnassignRequest(reason), Caller(me), Ip(h), ct)));
    }
}
