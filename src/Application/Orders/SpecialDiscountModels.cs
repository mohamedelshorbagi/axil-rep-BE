namespace AxilRep.Application.Orders;

public static class SpecialDiscountStatus
{
    public const string Pending = "pending", Approved = "approved", Rejected = "rejected";
}

public static class SpecialDiscountKind
{
    public const string Percent = "percent", Egp = "egp";
    public static readonly string[] All = [Percent, Egp];
}

/// <summary>One request per order. <see cref="Amount"/> is the EGP taken off the order once approved.</summary>
public sealed record SpecialDiscountRequest(
    Guid Id, Guid OrderId, string Status, string? Note, DateTimeOffset RequestedAt, string? DecisionKind, decimal? DecisionValue, decimal? Amount,
    string? RejectReason, DateTimeOffset? DecidedAt);

/// <summary>What the pharmacy sees on its order: whether it may still ask, and the request if there is one.</summary>
public sealed record SpecialDiscountStatusView(bool CanAsk, decimal Threshold, SpecialDiscountRequest? Request);

public sealed record AskSpecialDiscountRequest(string? Note);

/// <summary>Approve with a percent or an EGP value, or reject with a reason.</summary>
public sealed record DecideSpecialDiscountRequest(string? Kind, decimal? Value, string? Reason);

public sealed record SpecialDiscountQueueItem(
    Guid OrderId, long OrderNo, string OrderStatus, string RequestStatus, string PharmacyName, Guid? AreaId, decimal OrderNet, string? Note, DateTimeOffset RequestedAt);

public sealed record SpecialDiscountPage(IReadOnlyList<SpecialDiscountQueueItem> Items, int Total);

public sealed record SpecialDiscountDetail(SpecialDiscountRequest Request, Order Order, string PharmacyName, Guid? AreaId);

/// <summary>The decision with every figure already worked out by the service. The store only writes it.</summary>
public sealed record SpecialDiscountDecision(
    Guid OrderId, Guid DecidedBy, bool Approved, string? Kind, decimal? Value, decimal Amount, decimal NewNet, string? RejectReason);

public enum AskOutcome { Created, AlreadyAsked, OrderMoved }

public interface ISpecialDiscountStore
{
    Task<SpecialDiscountRequest?> GetAsync(Guid orderId, CancellationToken ct = default);
    /// <summary>Requests still waiting are listed only while their order is awaiting, oldest first. <paramref name="areas"/> null means every area.</summary>
    Task<(IReadOnlyList<SpecialDiscountQueueItem> Items, int Total)> ListAsync(string? status, IReadOnlyList<Guid>? areas, int skip, int take, CancellationToken ct = default);
    /// <summary>Saves the request, moves the order from requested to awaiting and writes its history row in one transaction.</summary>
    Task<AskOutcome> CreateAsync(Guid orderId, Guid requestedBy, string? note, CancellationToken ct = default);
    /// <summary>Saves the decision, the discount on the order, its new total and its move from awaiting back to requested in one transaction. False when the request or the order is no longer waiting.</summary>
    Task<bool> DecideAsync(SpecialDiscountDecision d, CancellationToken ct = default);
}

/// <summary>Tells the pharmacy about the decision (notification and SMS).</summary>
public interface ISpecialDiscountEvents
{
    Task DecidedAsync(Order order, bool approved, CancellationToken ct = default);
}
