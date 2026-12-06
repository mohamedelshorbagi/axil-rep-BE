using AxilRep.Application.Inventory;
using AxilRep.Application.Orders;

namespace AxilRep.Application.Fulfilment;

/// <summary>Where the units of a pick line come from: batches in the order to pick them (earliest expiry first, expired batches never offered).</summary>
public sealed record PickPart(Guid BatchId, string BatchNo, DateOnly ExpiryDate, int Units);

public sealed record PickLine(Guid ProductId, string Code, string NameEn, string NameAr, int Qty, int Held, IReadOnlyList<PickPart> Parts, bool Covered);

/// <summary>An accepted order with what the warehouse needs to prepare it, and the data for the printed receipt.</summary>
public sealed record PickPlan(Order Order, string PharmacyName, IReadOnlyList<PickLine> Lines, bool CanDispatch, Guid? DeliveryRepId);

/// <summary>Lowers what will be sent for a line (the rest becomes a pre-order). Lines not listed are sent in full.</summary>
public sealed record PickedLine(Guid ProductId, int Qty);
public sealed record ShortPickRequest(IReadOnlyList<PickedLine>? Lines, string? Reason);
public sealed record DispatchRequest(Guid DeliveryRepId);

/// <summary>A staff member the warehouse can hand an order to for delivery.</summary>
public sealed record DeliveryRep(Guid Id, string FullName, string? Phone);

public sealed record ShortPickResult(PickPlan Plan, Guid? PreorderId);

public enum DispatchOutcome { Dispatched, AlreadyDispatched, WrongStatus, WrongRep, RepNotFound, NotEnoughStock }
public sealed record DispatchResult(DispatchOutcome Outcome, IReadOnlyList<ReservationLine> Short);

public interface IFulfilmentStore
{
    /// <summary>
    /// One transaction: lowers the accepted quantities and totals of an order that is still in <paramref name="expectedStatus"/>, adds the pre-order for the rest
    /// (when there is one), and shrinks the stock holds to what will be sent. False when the order moved meanwhile.
    /// </summary>
    Task<bool> ShortPickAsync(Guid orderId, string expectedStatus, IReadOnlyDictionary<Guid, int> accepted, OrderTotals totals, NewOrder? preorder, Guid? by, string? reason, CancellationToken ct = default);

    /// <summary>
    /// One transaction: preparing to ontheway, the delivery assignment, and the stock taken out of the batches (earliest expiry first).
    /// If any line cannot be covered in full nothing changes. Repeating the call for the same rep changes nothing and says so.
    /// </summary>
    Task<DispatchResult> DispatchAsync(Guid orderId, Guid deliveryRepId, Guid? by, CancellationToken ct = default);

    /// <summary>Active users who can deliver (role sales_rep), by name.</summary>
    Task<IReadOnlyList<DeliveryRep>> ListDeliveryRepsAsync(CancellationToken ct = default);

    Task<Guid?> GetActiveRepAsync(Guid orderId, CancellationToken ct = default);
}
