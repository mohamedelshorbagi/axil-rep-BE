using AxilRep.Application.Catalog;

namespace AxilRep.Application.Orders;

public static class OrderStatus
{
    public const string Preorder = "preorder", Requested = "requested";
}

public static class PaymentMethod
{
    public const string Cash = "cash", Credit = "credit";
    public static readonly string[] All = [Cash, Credit];
}

/// <summary>What the client sends for one cart line. There is no price field: the server reads prices from the catalog.</summary>
public sealed record CartLineInput(Guid ProductId, int Qty);

/// <summary>PharmacyId is only used by staff ordering on a pharmacy's behalf; a pharmacy's own account always orders for itself.</summary>
/// <summary>ClientOrderId is made by the app: sending the same request again (offline replay, double tap) returns the same orders instead of creating new ones.</summary>
public sealed record PlaceOrderRequest(Guid? PharmacyId, string? PaymentMethod, IReadOnlyList<CartLineInput>? Lines, int PointsToUse = 0, string? Note = null, Guid? ClientOrderId = null);

/// <summary>Who is calling: the user id, whether they may order for a pharmacy, and their scopes (global or area:id).</summary>
public sealed record OrderCaller(Guid UserId, bool CanPlaceForPharmacy, IReadOnlyList<string> Scopes);

public sealed record PricedLine(
    Guid ProductId, string Code, string NameEn, string NameAr, int Qty,
    decimal UnitPrice, decimal ProductDiscountPct, decimal UnitNetPrice, decimal LineGross, decimal LineNet);

/// <summary>The price of one order. Order of discounts: product, then cash %, then special (set later by the sales manager), then points.</summary>
public sealed record PriceBreakdown(
    IReadOnlyList<PricedLine> Lines, decimal Gross, decimal ProductDiscount, decimal Subtotal,
    decimal CashDiscountPct, decimal CashDiscount, int PointsUsed, decimal PointsValue, decimal Net, bool CanAskSpecialDiscount);

/// <summary>An order as stored. QtyAccepted stays null until tele sales accepts it.</summary>
public sealed record OrderLineView(
    Guid ProductId, string Code, string NameEn, string NameAr, int QtyRequested, int? QtyAccepted,
    decimal UnitPrice, decimal ProductDiscountPct, decimal UnitNetPrice);

public sealed record Order(
    Guid Id, long OrderNo, Guid PharmacyId, string Status, string PaymentMethod, string? Note, Guid? ParentOrderId, bool PlacedByRep,
    decimal Gross, decimal ProductDiscount, decimal CashDiscountPct, decimal CashDiscount, decimal SpecialDiscount,
    int PointsUsed, decimal PointsValue, decimal Net, DateTimeOffset CreatedAt, IReadOnlyList<OrderLineView> Lines);

/// <summary>An order to insert. Ids are made by the service so the pre-order part can point at the main order.</summary>
public sealed record NewOrder(
    Guid Id, Guid PharmacyId, Guid? PlacedBy, bool PlacedByRep, Guid? ParentOrderId, string Status, string PaymentMethod, string? Note,
    PriceBreakdown Price);

/// <summary>The result of pricing a cart: the order to fulfil now and, when part of it is out of stock, the pre-order part.</summary>
public sealed record OrderPlan(PharmacyRef Pharmacy, bool PlacedByRep, string PaymentMethod, string? Note, PlannedOrder? Main, PlannedOrder? PreOrder);

public sealed record PlannedOrder(string Status, PriceBreakdown Price);

public sealed record PharmacyRef(Guid Id, string Name, Guid? AreaId, bool Active);

public sealed record SavedCartLine(Guid ProductId, int Qty);

public sealed record SavedCart(Guid Id, Guid PharmacyId, string Name, IReadOnlyList<SavedCartLine> Lines, DateTimeOffset UpdatedAt);

public sealed record SavedCartInput(Guid? PharmacyId, string? Name, IReadOnlyList<CartLineInput>? Lines);

/// <summary>A cart line with today's catalog data, so a saved cart or a reorder shows current prices and what can no longer be ordered.</summary>
public sealed record CartLineView(
    Guid ProductId, int Qty, string Code, string NameEn, string NameAr, decimal UnitPrice, decimal UnitNetPrice, bool PreOrder);

public sealed record CartView(Guid? Id, string? Name, IReadOnlyList<CartLineView> Lines, IReadOnlyList<Guid> Unavailable);

public interface IOrderStore
{
    Task<PharmacyRef?> GetPharmacyAsync(Guid id, CancellationToken ct = default);
    /// <summary>The pharmacy whose app account is this user (a pharmacy signs in with its own account), or null.</summary>
    Task<PharmacyRef?> GetPharmacyForUserAsync(Guid userId, CancellationToken ct = default);
    Task<IReadOnlyList<Product>> GetProductsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default);
    /// <summary>Saves every order, its lines and its first status-history row in one transaction. The main order comes first. False when an order with that id already exists (a replay that raced).</summary>
    Task<bool> PlaceAsync(IReadOnlyList<NewOrder> orders, CancellationToken ct = default);
    Task<Order?> GetOrderAsync(Guid id, CancellationToken ct = default);
    /// <summary>The pre-order parts split from this order.</summary>
    Task<IReadOnlyList<Order>> GetChildOrdersAsync(Guid parentId, CancellationToken ct = default);

    Task<IReadOnlyList<SavedCart>> ListCartsAsync(Guid pharmacyId, CancellationToken ct = default);
    Task<SavedCart?> GetCartAsync(Guid id, CancellationToken ct = default);
    Task<bool> CartNameTakenAsync(Guid pharmacyId, string name, Guid? exceptId, CancellationToken ct = default);
    Task<Guid> CreateCartAsync(Guid pharmacyId, string name, Guid? createdBy, IReadOnlyList<SavedCartLine> lines, CancellationToken ct = default);
    Task UpdateCartAsync(Guid id, string name, IReadOnlyList<SavedCartLine> lines, CancellationToken ct = default);
    Task DeleteCartAsync(Guid id, CancellationToken ct = default);
}

/// <summary>Loyalty points a pharmacy can spend. The ledger arrives with AXILR-118; until then nobody has points to spend.</summary>
public interface IPointsBalance
{
    Task<int> GetAvailableAsync(Guid pharmacyId, CancellationToken ct = default);
}

public sealed class NoPointsBalance : IPointsBalance
{
    public Task<int> GetAvailableAsync(Guid pharmacyId, CancellationToken ct = default) => Task.FromResult(0);
}

public sealed record ReservationLine(Guid ProductId, int Qty);

/// <summary>Reserves stock for an order from the moment it is placed. The inventory service (AXILR-72) implements it; until then nothing is reserved.</summary>
public interface IStockReservation
{
    Task ReserveAsync(Guid orderId, IReadOnlyList<ReservationLine> lines, CancellationToken ct = default);
}

public sealed class NoStockReservation : IStockReservation
{
    public Task ReserveAsync(Guid orderId, IReadOnlyList<ReservationLine> lines, CancellationToken ct = default) => Task.CompletedTask;
}
