using AxilRep.Application.Catalog;

namespace AxilRep.Application.Orders;

public static class OrderStatus
{
    public const string Preorder = "preorder", Requested = "requested", Awaiting = "awaiting", Accepted = "accepted", Preparing = "preparing",
        OnTheWay = "ontheway", Delivered = "delivered", Cancelled = "cancelled", Rejected = "rejected";

    public static readonly string[] All = [Preorder, Requested, Awaiting, Accepted, Preparing, OnTheWay, Delivered, Cancelled, Rejected];
}

/// <summary>The order lifecycle. The database trigger enforces the same table, so a bug here can never write an illegal move.</summary>
public static class OrderStateMachine
{
    public static readonly IReadOnlyDictionary<string, string[]> Moves = new Dictionary<string, string[]>
    {
        [OrderStatus.Preorder] = [OrderStatus.Requested, OrderStatus.Cancelled],              // requested = stock arrived
        [OrderStatus.Requested] = [OrderStatus.Awaiting, OrderStatus.Accepted, OrderStatus.Rejected, OrderStatus.Cancelled],
        [OrderStatus.Awaiting] = [OrderStatus.Requested, OrderStatus.Rejected, OrderStatus.Cancelled],   // back to requested once the special discount is decided
        [OrderStatus.Accepted] = [OrderStatus.Preparing],
        [OrderStatus.Preparing] = [OrderStatus.OnTheWay],
        [OrderStatus.OnTheWay] = [OrderStatus.Delivered],
        [OrderStatus.Delivered] = [],
        [OrderStatus.Cancelled] = [],
        [OrderStatus.Rejected] = []
    };

    public static bool CanMove(string from, string to) => Moves.TryGetValue(from, out var next) && next.Contains(to);

    public static bool IsFinal(string status) => Moves.TryGetValue(status, out var next) && next.Length == 0;

    /// <summary>A pharmacy may cancel only while nobody has accepted the order yet.</summary>
    public static bool CanCancel(string status) => CanMove(status, OrderStatus.Cancelled);

    /// <summary>Statuses where stock is held for the order: from placement until it goes out for delivery.</summary>
    public static bool HoldsStock(string status) => status is OrderStatus.Requested or OrderStatus.Awaiting or OrderStatus.Accepted or OrderStatus.Preparing;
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
    PriceBreakdown Price, AxilRep.Application.Admin.AuditRecord? Audit = null);

/// <summary>The result of pricing a cart: the order to fulfil now and, when part of it is out of stock, the pre-order part.</summary>
public sealed record OrderPlan(PharmacyRef Pharmacy, bool PlacedByRep, string PaymentMethod, string? Note, PlannedOrder? Main, PlannedOrder? PreOrder);

public sealed record PlannedOrder(string Status, PriceBreakdown Price);

public sealed record PharmacyRef(Guid Id, string Name, Guid? AreaId, bool Active, Guid? UserId = null);

public sealed record OrderSummary(
    Guid Id, long OrderNo, string Status, string PaymentMethod, decimal Net, DateTimeOffset CreatedAt, Guid? ParentOrderId, bool PlacedByRep, int LineCount);

public sealed record OrderPage(IReadOnlyList<OrderSummary> Items, int Total);

/// <summary>One step of an order's timeline. ByPharmacy tells whether the pharmacy itself did it; staff names are not shown to the pharmacy.</summary>
public sealed record TimelineEntry(string? FromStatus, string ToStatus, DateTimeOffset At, bool ByPharmacy, string? Reason);

public sealed record TimelineRow(string? FromStatus, string ToStatus, DateTimeOffset At, Guid? ChangedBy, string? Reason);

public sealed record OrderStatusChanged(Guid OrderId, long OrderNo, Guid PharmacyId, string From, string To, Guid? ChangedBy, string? Reason);

/// <summary>Where status changes are announced. The default sends a notification to the pharmacy account; other listeners can be added without touching the order rules.</summary>
public interface IOrderEvents
{
    Task PublishAsync(OrderStatusChanged e, CancellationToken ct = default);
}

public sealed record CancelOrderRequest(string? Reason);

// ---------- order desk (tele sales) ----------

public sealed record DeskQuery(string? Status, Guid? PharmacyId, Guid? AreaId, long? OrderNo, IReadOnlyList<Guid>? Areas, int Skip, int Take);

public sealed record DeskOrderSummary(
    Guid Id, long OrderNo, string Status, string PaymentMethod, decimal Net, DateTimeOffset CreatedAt, Guid? ParentOrderId, bool PlacedByRep,
    int LineCount, Guid PharmacyId, string PharmacyName, Guid? AreaId);

public sealed record DeskOrderPage(IReadOnlyList<DeskOrderSummary> Items, int Total);

public sealed record DeskTimelineEntry(string? FromStatus, string ToStatus, DateTimeOffset At, Guid? ChangedBy, string? Reason);

public sealed record DeskOrder(Order Order, string PharmacyName, Guid? AreaId, IReadOnlyList<DeskTimelineEntry> Timeline);

public sealed record DeskCaller(Guid UserId, IReadOnlyList<string> Scopes);

public sealed record QuantityEdit(Guid ProductId, int Qty);

public sealed record EditQuantitiesRequest(IReadOnlyList<QuantityEdit>? Lines, string? Reason);

public sealed record DeskReasonRequest(string? Reason);

/// <summary>The money columns of an order after its quantities changed.</summary>
public sealed record OrderTotals(decimal Gross, decimal ProductDiscount, decimal CashDiscount, decimal Net);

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
    Task<(IReadOnlyList<OrderSummary> Items, int Total)> ListOrdersAsync(Guid pharmacyId, string? status, int skip, int take, CancellationToken ct = default);
    Task<IReadOnlyList<TimelineRow>> GetTimelineAsync(Guid orderId, CancellationToken ct = default);
    /// <summary>Moves the order from one status to the next and writes the history row in one transaction. False when the order is no longer in the status it was read in (someone else moved it first).</summary>
    /// <param name="fillAccepted">Accepting an order: every line without an accepted quantity gets its requested quantity.</param>
    Task<bool> TransitionAsync(Guid orderId, string from, string to, Guid? changedBy, string? reason, CancellationToken ct = default, bool fillAccepted = false);
    /// <summary>The desk's view across pharmacies. <see cref="DeskQuery.Areas"/> null means every area.</summary>
    Task<(IReadOnlyList<DeskOrderSummary> Items, int Total)> ListDeskAsync(DeskQuery query, CancellationToken ct = default);
    /// <summary>Saves the accepted quantities and the new totals of an order that is still in <paramref name="expectedStatus"/>. False when it moved meanwhile.</summary>
    Task<bool> SaveQuantitiesAsync(Guid orderId, string expectedStatus, IReadOnlyDictionary<Guid, int> accepted, OrderTotals totals, CancellationToken ct = default);
    /// <summary>The account and language the pharmacy is told in.</summary>
    Task<(Guid? UserId, string Locale)?> GetPharmacyRecipientAsync(Guid pharmacyId, CancellationToken ct = default);
    /// <summary>The phone the pharmacy's SMS goes to, or null when it has none.</summary>
    Task<string?> GetPharmacyPhoneAsync(Guid pharmacyId, CancellationToken ct = default);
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
    /// <summary>The desk lowered the accepted quantities: hold only what is now accepted.</summary>
    Task ResizeAsync(Guid orderId, IReadOnlyList<ReservationLine> lines, CancellationToken ct = default);
    /// <summary>Gives the held stock back (cancelled or rejected order). Safe to call more than once.</summary>
    Task ReleaseAsync(Guid orderId, CancellationToken ct = default);
}

public sealed class NoStockReservation : IStockReservation
{
    public Task ReleaseAsync(Guid orderId, CancellationToken ct = default) => Task.CompletedTask;
    public Task ResizeAsync(Guid orderId, IReadOnlyList<ReservationLine> lines, CancellationToken ct = default) => Task.CompletedTask;
    public Task ReserveAsync(Guid orderId, IReadOnlyList<ReservationLine> lines, CancellationToken ct = default) => Task.CompletedTask;
}
