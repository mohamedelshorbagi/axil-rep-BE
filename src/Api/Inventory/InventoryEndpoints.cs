using System.Security.Claims;
using AxilRep.Api.Admin;
using AxilRep.Application.Admin;
using AxilRep.Application.Inventory;

namespace AxilRep.Api.Inventory;

public static class InventoryEndpoints
{
    private const string Module = "warehouse";
    public const string View = "inventory.view", Manage = "inventory.manage";

    private static Guid Actor(ClaimsPrincipal u) => Guid.TryParse(u.FindFirstValue("sub"), out var id) ? id : Guid.Empty;

    private static IResult Fail(AdminError e, string message) => e switch
    {
        AdminError.NotFound => Results.NotFound(new { error = message }),
        AdminError.Conflict => Results.Conflict(new { error = message }),
        AdminError.Forbidden => Results.Json(new { error = message }, statusCode: StatusCodes.Status403Forbidden),
        _ => Results.BadRequest(new { error = message })
    };

    private static IResult Result<T>(AdminResult<T> r) => r.Succeeded ? Results.Ok(r.Value) : Fail(r.Error!.Value, r.Message!);

    public static void MapInventoryEndpoints(this WebApplication app)
    {
        var g = app.MapGroup("/inventory").WithTags("Inventory").RequireAuthorization().RequireModule(Module);

        // reading stock: permission inventory.view (or inventory.manage)
        var read = g.MapGroup("").RequireAuthorization(p => p.RequireAssertion(c =>
            c.User.HasClaim("permission", View) || c.User.HasClaim("permission", Manage)));
        read.MapGet("/stock", async (string? search, bool? lowOnly, int? skip, int? take, InventoryService svc, CancellationToken ct) =>
            Result(await svc.ListAsync(search, lowOnly ?? false, skip, take, ct)));
        read.MapGet("/stock/{productId:guid}", async (Guid productId, InventoryService svc, CancellationToken ct) => Result(await svc.GetAsync(productId, ct)));
        read.MapGet("/stock/{productId:guid}/batches", async (Guid productId, bool? includeEmpty, InventoryService svc, CancellationToken ct) =>
            Result(await svc.BatchesAsync(productId, includeEmpty ?? false, ct)));
        read.MapGet("/movements", async (Guid? productId, Guid? batchId, int? skip, int? take, InventoryService svc, CancellationToken ct) =>
            Result(await svc.MovementsAsync(productId, batchId, skip, take, ct)));

        // changing stock: permission inventory.manage
        var write = g.MapGroup("").RequireAuthorization($"perm:{Manage}");
        write.MapPost("/receive", async (ReceiveStockRequest r, InventoryService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.ReceiveAsync(r, Actor(me), ct)));
        write.MapPost("/count", async (CountStockRequest r, InventoryService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.CountAsync(r, Actor(me), ct)));
        write.MapPost("/write-off", async (WriteOffRequest r, InventoryService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.WriteOffAsync(r, Actor(me), ct)));
        write.MapPut("/stock/{productId:guid}/min-level", async (Guid productId, SetMinLevelRequest r, InventoryService svc, ClaimsPrincipal me, CancellationToken ct) =>
            Result(await svc.SetMinLevelAsync(productId, r, Actor(me), ct)));
    }
}
