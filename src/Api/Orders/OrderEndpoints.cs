using System.Security.Claims;
using AxilRep.Api.Admin;
using AxilRep.Api.Auth;
using AxilRep.Application.Admin;
using AxilRep.Api.Print;
using AxilRep.Application.Orders;
using AxilRep.Application.Print;

namespace AxilRep.Api.Orders;

public static class OrderEndpoints
{
    private const string Module = "orders";
    public const string PlaceForPharmacy = "orders.place_for_pharmacy";

    private static OrderCaller Caller(ClaimsPrincipal u) => new(
        Guid.TryParse(u.FindFirstValue("sub"), out var id) ? id : Guid.Empty,
        u.HasClaim("permission", PlaceForPharmacy),
        u.FindAll(JwtTokenIssuer.ScopeClaim).Select(c => c.Value).ToList());

    public const string Desk = "orders.desk";
    public const string DecideSpecialDiscount = "orders.special_discount.decide";

    private static DeskCaller DeskWho(ClaimsPrincipal u) => new(
        Guid.TryParse(u.FindFirstValue("sub"), out var id) ? id : Guid.Empty,
        u.FindAll(JwtTokenIssuer.ScopeClaim).Select(c => c.Value).ToList());

    private static IResult Fail(AdminError e, string message) => e switch
    {
        AdminError.NotFound => Results.NotFound(new { error = message }),
        AdminError.Conflict => Results.Conflict(new { error = message }),
        AdminError.Forbidden => Results.Json(new { error = message }, statusCode: StatusCodes.Status403Forbidden),
        _ => Results.BadRequest(new { error = message })
    };

    private static IResult Result<T>(AdminResult<T> r) => r.Succeeded ? Results.Ok(r.Value) : Fail(r.Error!.Value, r.Message!);

    public static void MapOrderEndpoints(this WebApplication app)
    {
        var g = app.MapGroup("/orders").WithTags("Orders").RequireAuthorization().RequireModule(Module);

        // Prices a cart the way placing it would, so the cart screen shows server totals. Nothing is saved.
        g.MapPost("/quote", async (PlaceOrderRequest r, OrderService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.QuoteAsync(r, Caller(me), ct)));

        // Returns the main order and, when part of the cart was out of stock, the pre-order part as a second order.
        g.MapPost("", async (PlaceOrderRequest r, OrderService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) => Result(await svc.PlaceAsync(r, Caller(me), ct, h.Connection.RemoteIpAddress?.ToString())));

        // the pharmacy's own orders, newest first; staff with the permission add ?pharmacyId=
        g.MapGet("", async (Guid? pharmacyId, string? status, int? skip, int? take, OrderService svc, ClaimsPrincipal me, CancellationToken ct) =>
            Result(await svc.ListAsync(pharmacyId, status, skip, take, Caller(me), ct)));

        // the pharmacy asks for a special discount (a note at most; the amount is the sales manager's decision)
        g.MapGet("/{id:guid}/special-discount", async (Guid id, SpecialDiscountService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.StatusAsync(id, Caller(me), ct)));
        g.MapPost("/{id:guid}/special-discount", async (Guid id, AskSpecialDiscountRequest r, SpecialDiscountService svc, ClaimsPrincipal me, CancellationToken ct) =>
            Result(await svc.AskAsync(id, r, Caller(me), ct)));

        g.MapGet("/{id:guid}/timeline", async (Guid id, OrderService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.TimelineAsync(id, Caller(me), ct)));

        // allowed only while the order is pre-order, requested or awaiting
        g.MapPost("/{id:guid}/cancel", async (Guid id, CancelOrderRequest r, OrderService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.CancelAsync(id, r, Caller(me), ct)));

        // a printable page of the order (invoice style); lang=ar or en, default is the company's language
        g.MapGet("/{id:guid}/print", async (Guid id, string? lang, PrintService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            PrintResults.Of(h, await svc.OrderAsync(id, lang, Caller(me), ct)));

        g.MapGet("/{id:guid}", async (Guid id, OrderService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.GetAsync(id, Caller(me), ct)));

        g.MapPost("/{id:guid}/reorder", async (Guid id, OrderService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.ReorderAsync(id, Caller(me), ct)));

        // tele sales: the queue of incoming orders and the decisions on them (permission orders.desk, limited to the caller's areas)
        var desk = app.MapGroup("/desk/orders").WithTags("Order desk").RequireAuthorization($"perm:{Desk}").RequireModule(Module);

        desk.MapGet("", async (string? status, Guid? pharmacyId, Guid? areaId, long? orderNo, int? skip, int? take, OrderDeskService svc, ClaimsPrincipal me, CancellationToken ct) =>
            Result(await svc.ListAsync(status, pharmacyId, areaId, orderNo, skip, take, DeskWho(me), ct)));
        app.MapGroup("/desk/on-behalf").WithTags("Order desk").RequireAuthorization($"perm:{Desk}").RequireModule(Module)
            .MapGet("", async (DateTimeOffset? from, DateTimeOffset? to, Guid? actorId, Guid? pharmacyId, int? skip, int? take, OnBehalfService svc, ClaimsPrincipal me, CancellationToken ct) =>
                Result(await svc.ListAsync(new OnBehalfQuery(from, to, actorId, pharmacyId, skip ?? 0, take ?? 20), DeskWho(me), ct)));
        desk.MapGet("/{id:guid}/print", async (Guid id, string? lang, PrintService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            PrintResults.Of(h, await svc.DeskOrderAsync(id, lang, DeskWho(me), ct)));
        desk.MapGet("/{id:guid}", async (Guid id, OrderDeskService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.GetAsync(id, DeskWho(me), ct)));
        desk.MapPut("/{id:guid}/quantities", async (Guid id, EditQuantitiesRequest r, OrderDeskService svc, ClaimsPrincipal me, CancellationToken ct) =>
            Result(await svc.EditQuantitiesAsync(id, r, DeskWho(me), ct)));
        desk.MapPost("/{id:guid}/accept", async (Guid id, OrderDeskService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.AcceptAsync(id, DeskWho(me), ct)));
        desk.MapPost("/{id:guid}/reject", async (Guid id, DeskReasonRequest r, OrderDeskService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.RejectAsync(id, r, DeskWho(me), ct)));
        desk.MapPost("/{id:guid}/cancel", async (Guid id, DeskReasonRequest r, OrderDeskService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.CancelAsync(id, r, DeskWho(me), ct)));

        // the sales manager decides special discounts (permission orders.special_discount.decide, limited to the caller's areas)
        var sd = app.MapGroup("/special-discounts").WithTags("Special discounts").RequireAuthorization($"perm:{DecideSpecialDiscount}").RequireModule(Module);

        sd.MapGet("", async (string? status, int? skip, int? take, SpecialDiscountService svc, ClaimsPrincipal me, CancellationToken ct) =>
            Result(await svc.ListAsync(status, skip, take, DeskWho(me), ct)));
        sd.MapGet("/{orderId:guid}", async (Guid orderId, SpecialDiscountService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.GetAsync(orderId, DeskWho(me), ct)));
        sd.MapPost("/{orderId:guid}/approve", async (Guid orderId, DecideSpecialDiscountRequest r, SpecialDiscountService svc, ClaimsPrincipal me, CancellationToken ct) =>
            Result(await svc.ApproveAsync(orderId, r, DeskWho(me), ct)));
        sd.MapPost("/{orderId:guid}/reject", async (Guid orderId, DecideSpecialDiscountRequest r, SpecialDiscountService svc, ClaimsPrincipal me, CancellationToken ct) =>
            Result(await svc.RejectAsync(orderId, r, DeskWho(me), ct)));

        var carts = app.MapGroup("/saved-carts").WithTags("Orders").RequireAuthorization().RequireModule(Module);

        carts.MapGet("", async (Guid? pharmacyId, OrderService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.ListCartsAsync(pharmacyId, Caller(me), ct)));
        carts.MapGet("/{id:guid}", async (Guid id, OrderService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.GetCartAsync(id, Caller(me), ct)));
        carts.MapPost("", async (SavedCartInput i, OrderService svc, ClaimsPrincipal me, CancellationToken ct) =>
        {
            var r = await svc.CreateCartAsync(i, Caller(me), ct);
            return r.Succeeded ? Results.Created($"/saved-carts/{r.Value!.Id}", r.Value) : Fail(r.Error!.Value, r.Message!);
        });
        carts.MapPut("/{id:guid}", async (Guid id, SavedCartInput i, OrderService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.UpdateCartAsync(id, i, Caller(me), ct)));
        carts.MapDelete("/{id:guid}", async (Guid id, OrderService svc, ClaimsPrincipal me, CancellationToken ct) =>
        {
            var r = await svc.DeleteCartAsync(id, Caller(me), ct);
            return r.Succeeded ? Results.NoContent() : Fail(r.Error!.Value, r.Message!);
        });
    }
}
