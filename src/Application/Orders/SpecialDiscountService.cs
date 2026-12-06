using AxilRep.Application.Admin;
using AxilRep.Application.Pricing;

namespace AxilRep.Application.Orders;

/// <summary>
/// The pharmacy only asks (an optional note, never a percentage). The sales manager approves with a percent or an EGP value, or rejects with a reason.
/// The order waits in 'awaiting' until it is decided and then returns to 'requested'. One request per order, ever.
/// Price order: product discount, then cash discount, then special discount, then points.
/// </summary>
public sealed class SpecialDiscountService(IOrderStore orders, ISpecialDiscountStore store, PricingService pricing, IOrderEvents orderEvents, ISpecialDiscountEvents events)
{
    public const int MaxNote = 500, MaxReason = 500, MaxPage = 100;

    private static AdminResult<T> NotFound<T>() => AdminResult<T>.Fail(AdminError.NotFound, "Order not found");

    private async Task<(Order? Order, PharmacyRef? Pharmacy)> LoadForPharmacyAsync(Guid orderId, OrderCaller who, CancellationToken ct)
    {
        var order = await orders.GetOrderAsync(orderId, ct);
        if (order is null) return (null, null);
        var pharmacy = await orders.GetPharmacyAsync(order.PharmacyId, ct);
        if (pharmacy is null) return (null, null);
        var own = await orders.GetPharmacyForUserAsync(who.UserId, ct);
        var allowed = own?.Id == pharmacy.Id || (who.CanPlaceForPharmacy && OrderDeskService.InScope(pharmacy.AreaId, who.Scopes));
        return allowed ? (order, pharmacy) : (null, null);
    }

    // ---------- the pharmacy ----------

    public async Task<AdminResult<SpecialDiscountStatusView>> StatusAsync(Guid orderId, OrderCaller who, CancellationToken ct = default)
    {
        var (order, _) = await LoadForPharmacyAsync(orderId, who, ct);
        if (order is null) return NotFound<SpecialDiscountStatusView>();
        var rules = await pricing.GetSnapshotAsync(ct);
        var request = await store.GetAsync(orderId, ct);
        return AdminResult<SpecialDiscountStatusView>.Ok(new SpecialDiscountStatusView(CanAsk(order, rules, request), rules.SpecialDiscountThresholdEgp, request));
    }

    private static bool CanAsk(Order order, PricingSnapshot rules, SpecialDiscountRequest? existing) =>
        existing is null && order.Status == OrderStatus.Requested && order.Net > rules.SpecialDiscountThresholdEgp;

    /// <summary>Asks once, only while the order is requested and its total is above the threshold. The order then waits in awaiting.</summary>
    public async Task<AdminResult<SpecialDiscountStatusView>> AskAsync(Guid orderId, AskSpecialDiscountRequest r, OrderCaller who, CancellationToken ct = default)
    {
        var (order, _) = await LoadForPharmacyAsync(orderId, who, ct);
        if (order is null) return NotFound<SpecialDiscountStatusView>();
        var note = string.IsNullOrWhiteSpace(r.Note) ? null : r.Note.Trim();
        if ((note?.Length ?? 0) > MaxNote) return AdminResult<SpecialDiscountStatusView>.Fail(AdminError.Invalid, $"The note is limited to {MaxNote} characters");
        if (await store.GetAsync(orderId, ct) is not null) return AdminResult<SpecialDiscountStatusView>.Fail(AdminError.Conflict, "A special discount was already asked for this order");
        if (order.Status != OrderStatus.Requested) return AdminResult<SpecialDiscountStatusView>.Fail(AdminError.Conflict, "A special discount can only be asked for before the order is accepted");
        var rules = await pricing.GetSnapshotAsync(ct);
        if (order.Net <= rules.SpecialDiscountThresholdEgp)
            return AdminResult<SpecialDiscountStatusView>.Fail(AdminError.Invalid, $"A special discount can be asked for orders above {rules.SpecialDiscountThresholdEgp:0.##} EGP");

        switch (await store.CreateAsync(orderId, who.UserId, note, ct))
        {
            case AskOutcome.AlreadyAsked: return AdminResult<SpecialDiscountStatusView>.Fail(AdminError.Conflict, "A special discount was already asked for this order");
            case AskOutcome.OrderMoved: return AdminResult<SpecialDiscountStatusView>.Fail(AdminError.Conflict, "The order changed while you were asking. Refresh and check its status");
        }
        try { await orderEvents.PublishAsync(new OrderStatusChanged(orderId, order.OrderNo, order.PharmacyId, OrderStatus.Requested, OrderStatus.Awaiting, who.UserId, null), ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
        return await StatusAsync(orderId, who, ct);
    }

    // ---------- the sales manager ----------

    private static IReadOnlyList<Guid>? AreasOf(DeskCaller who) => OrderDeskService.AreasOf(who);

    public async Task<AdminResult<SpecialDiscountPage>> ListAsync(string? status, int? skip, int? take, DeskCaller who, CancellationToken ct = default)
    {
        if (status is not null && status is not (SpecialDiscountStatus.Pending or SpecialDiscountStatus.Approved or SpecialDiscountStatus.Rejected))
            return AdminResult<SpecialDiscountPage>.Fail(AdminError.Invalid, "Unknown status");
        var (items, total) = await store.ListAsync(status, AreasOf(who), Math.Max(0, skip ?? 0), Math.Clamp(take ?? 20, 1, MaxPage), ct);
        return AdminResult<SpecialDiscountPage>.Ok(new SpecialDiscountPage(items, total));
    }

    private async Task<(SpecialDiscountRequest? Request, Order? Order, PharmacyRef? Pharmacy)> LoadForManagerAsync(Guid orderId, DeskCaller who, CancellationToken ct)
    {
        var order = await orders.GetOrderAsync(orderId, ct);
        var request = order is null ? null : await store.GetAsync(orderId, ct);
        var pharmacy = order is null ? null : await orders.GetPharmacyAsync(order.PharmacyId, ct);
        return request is null || pharmacy is null || !OrderDeskService.InScope(pharmacy.AreaId, who.Scopes) ? (null, null, null) : (request, order, pharmacy);
    }

    public async Task<AdminResult<SpecialDiscountDetail>> GetAsync(Guid orderId, DeskCaller who, CancellationToken ct = default)
    {
        var (request, order, pharmacy) = await LoadForManagerAsync(orderId, who, ct);
        return request is null ? NotFound<SpecialDiscountDetail>() : AdminResult<SpecialDiscountDetail>.Ok(new SpecialDiscountDetail(request, order!, pharmacy!.Name, pharmacy.AreaId));
    }

    /// <summary>Approves with a percent (up to 100) or an EGP value. The discount comes off what is left after the cash discount; points are taken off after it.</summary>
    public async Task<AdminResult<SpecialDiscountDetail>> ApproveAsync(Guid orderId, DecideSpecialDiscountRequest r, DeskCaller who, CancellationToken ct = default)
    {
        var (request, order, pharmacy) = await LoadForManagerAsync(orderId, who, ct);
        if (request is null) return NotFound<SpecialDiscountDetail>();
        if (r.Kind is null || !SpecialDiscountKind.All.Contains(r.Kind)) return AdminResult<SpecialDiscountDetail>.Fail(AdminError.Invalid, "Choose percent or EGP");
        if (r.Value is not { } value || value <= 0) return AdminResult<SpecialDiscountDetail>.Fail(AdminError.Invalid, "The discount must be more than zero");
        if (r.Kind == SpecialDiscountKind.Percent && value > 100) return AdminResult<SpecialDiscountDetail>.Fail(AdminError.Invalid, "A percent cannot be more than 100");
        if (decimal.Round(value, 2) != value) return AdminResult<SpecialDiscountDetail>.Fail(AdminError.Invalid, "Use at most two decimals");
        var waiting = CheckWaiting(request, order!);
        if (waiting is not null) return AdminResult<SpecialDiscountDetail>.Fail(AdminError.Conflict, waiting);

        var baseAmount = order!.Gross - order.ProductDiscount - order.CashDiscount;
        var amount = r.Kind == SpecialDiscountKind.Percent ? PriceEngine.Round(baseAmount * value / 100m) : value;
        if (amount > baseAmount) return AdminResult<SpecialDiscountDetail>.Fail(AdminError.Invalid, "The discount is more than the order total");
        var net = baseAmount - amount - order.PointsValue;
        if (net < 0) return AdminResult<SpecialDiscountDetail>.Fail(AdminError.Invalid, "The discount and the points used together are more than the order total");

        return await SaveAsync(new SpecialDiscountDecision(orderId, who.UserId, true, r.Kind, value, amount, net, null), order, pharmacy!, true, ct);
    }

    public async Task<AdminResult<SpecialDiscountDetail>> RejectAsync(Guid orderId, DecideSpecialDiscountRequest r, DeskCaller who, CancellationToken ct = default)
    {
        var (request, order, pharmacy) = await LoadForManagerAsync(orderId, who, ct);
        if (request is null) return NotFound<SpecialDiscountDetail>();
        var reason = string.IsNullOrWhiteSpace(r.Reason) ? null : r.Reason.Trim();
        if (reason is null) return AdminResult<SpecialDiscountDetail>.Fail(AdminError.Invalid, "A reason is required");
        if (reason.Length > MaxReason) return AdminResult<SpecialDiscountDetail>.Fail(AdminError.Invalid, $"The reason is limited to {MaxReason} characters");
        var waiting = CheckWaiting(request, order!);
        if (waiting is not null) return AdminResult<SpecialDiscountDetail>.Fail(AdminError.Conflict, waiting);
        return await SaveAsync(new SpecialDiscountDecision(orderId, who.UserId, false, null, null, 0m, order!.Net, reason), order, pharmacy!, false, ct);
    }

    private static string? CheckWaiting(SpecialDiscountRequest request, Order order) =>
        request.Status != SpecialDiscountStatus.Pending ? "This request was already decided"
        : order.Status != OrderStatus.Awaiting ? $"The order is {order.Status}, so there is nothing to decide"
        : null;

    private async Task<AdminResult<SpecialDiscountDetail>> SaveAsync(SpecialDiscountDecision d, Order order, PharmacyRef pharmacy, bool approved, CancellationToken ct)
    {
        if (!await store.DecideAsync(d, ct))
            return AdminResult<SpecialDiscountDetail>.Fail(AdminError.Conflict, "The request changed while you were deciding. Refresh and check it");
        var fresh = (await orders.GetOrderAsync(d.OrderId, ct))!;
        // the decision is saved; telling the pharmacy must never undo it
        try { await events.DecidedAsync(fresh, approved, ct); } catch (Exception ex) when (ex is not OperationCanceledException) { }
        var request = (await store.GetAsync(d.OrderId, ct))!;
        return AdminResult<SpecialDiscountDetail>.Ok(new SpecialDiscountDetail(request, fresh, pharmacy.Name, pharmacy.AreaId));
    }
}
