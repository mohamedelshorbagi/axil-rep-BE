using System.Security.Claims;
using AxilRep.Api.Admin;
using AxilRep.Application.Admin;
using AxilRep.Application.Catalog;

namespace AxilRep.Api.Catalog;

public sealed record AvailabilityRequest(string? Value);

public static class CatalogEndpoints
{
    private const string Module = "catalog";
    private static Guid Actor(ClaimsPrincipal u) => Guid.TryParse(u.FindFirstValue("sub"), out var id) ? id : Guid.Empty;
    private static string? Ip(HttpContext h) => h.Connection.RemoteIpAddress?.ToString();

    private static IResult Fail(AdminError e, string message) => e switch
    {
        AdminError.NotFound => Results.NotFound(new { error = message }),
        AdminError.Conflict => Results.Conflict(new { error = message }),
        _ => Results.BadRequest(new { error = message })
    };

    public static void MapCatalogEndpoints(this WebApplication app)
    {
        // Read side for every signed-in user and every app. Inactive products are only visible to those who manage the catalog.
        var read = app.MapGroup("/catalog/products").WithTags("Catalog").RequireAuthorization().RequireModule(Module);

        read.MapGet("", async (Guid? lineId, string? search, bool? includeInactive, int? skip, int? take, CatalogService svc, ClaimsPrincipal me, CancellationToken ct) =>
        {
            var inactive = (includeInactive ?? false) && me.HasClaim("permission", "catalog.manage");
            return Results.Ok(await svc.ListAsync(new ProductQuery(lineId, search, inactive, skip ?? 0, take ?? 50), ct));
        });

        read.MapGet("/{id:guid}", async (Guid id, CatalogService svc, ClaimsPrincipal me, CancellationToken ct) =>
        {
            var p = await svc.GetAsync(id, me.HasClaim("permission", "catalog.manage"), ct);
            return p is null ? Results.NotFound() : Results.Ok(p);
        });

        var admin = app.MapGroup("/admin/products").WithTags("Catalog").RequireAuthorization().RequireModule(Module);

        admin.MapPost("", async (ProductInput r, CatalogService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
        {
            var res = await svc.CreateAsync(r, Actor(me), Ip(h), ct);
            return res.Succeeded ? Results.Created($"/catalog/products/{res.Value!.Id}", res.Value) : Fail(res.Error!.Value, res.Message!);
        }).RequireAuthorization("perm:catalog.manage");

        admin.MapPut("/{id:guid}", async (Guid id, ProductInput r, CatalogService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
        {
            var res = await svc.UpdateAsync(id, r, Actor(me), Ip(h), ct);
            return res.Succeeded ? Results.Ok(res.Value) : Fail(res.Error!.Value, res.Message!);
        }).RequireAuthorization("perm:catalog.manage");

        admin.MapPut("/{id:guid}/availability", async (Guid id, AvailabilityRequest r, CatalogService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
        {
            var res = await svc.SetOverrideAsync(id, r.Value, Actor(me), Ip(h), ct);
            return res.Succeeded ? Results.Ok(res.Value) : Fail(res.Error!.Value, res.Message!);
        }).RequireAuthorization("perm:catalog.availability");
    }
}
