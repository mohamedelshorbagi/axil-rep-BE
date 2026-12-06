using AxilRep.Application.Admin;
using AxilRep.Application.Auth;
using System.Text.Json;

namespace AxilRep.Application.Orders;

/// <summary>
/// What tele sales does with incoming orders: see the queue, lower quantities, accept (the order then waits in the warehouse queue),
/// reject with a reason, or cancel. Every action checks the caller's area scope and the order's current status; a stale screen gets a conflict, never a silent overwrite.
/// </summary>
public sealed class OrderDeskService(IOrderStore store, IStockReservation reservation, IOrderEvents events, IAuditWriter audit)
{
    public const int MaxPage = 100, MaxReason = 500, MaxEditLines = 100;

    public static bool InScope(Guid? areaId, IEnumerable<string> scopes) =>
        scopes.Contains(ScopeAccess.Global) || (areaId is { } a && ScopeAccess.CanAccess(scopes, "area", a));

    private static readonly AdminResult<DeskOrder> NotFound = AdminResult<DeskOrder>.Fail(AdminError.NotFound, "Order not found");

    /// <summary>Areas the caller may see: null for every area, otherwise the listed ones (possibly none).</summary>
    private static IReadOnlyList<Guid>? AreasOf(DeskCaller who)
    {
        if (who.Scopes.Contains(ScopeAccess.Global)) return null;
        return who.Scopes.Select(s => s.Split(':', 2)).Where(p => p.Length == 2 && p[0] == "area" && Guid.TryParse(p[1], out _)).Select(p => Guid.Parse(p[1])).Distinct().ToList();
    }

    public async Task<AdminResult<DeskOrderPage>> ListAsync(string? status, Guid? pharmacyId, Guid? areaId, long? orderNo, int? skip, int? take, DeskCaller who, CancellationToken ct = default)
    {
        if (status is not null && !OrderStatus.All.Contains(status)) return AdminResult<DeskOrderPage>.Fail(AdminError.Invalid, "Unknown status");
        var areas = AreasOf(who);
        if (areaId is { } a && areas is not null && !areas.Contains(a)) return AdminResult<DeskOrderPage>.Ok(new DeskOrderPage([], 0));
        var (items, total) = await store.ListDeskAsync(new DeskQuery(status, pharmacyId, areaId, orderNo, areas, Math.Max(0, skip ?? 0), Math.Clamp(take ?? 20, 1, MaxPage)), ct);
        return AdminResult<DeskOrderPage>.Ok(new DeskOrderPage(items, total));
    }

    private async Task<(Order? Order, PharmacyRef? Pharmacy)> LoadAsync(Guid id, DeskCaller who, CancellationToken ct)
    {
        var order = await store.GetOrderAsync(id, ct);
        if (order is null) return (null, null);
        var pharmacy = await store.GetPharmacyAsync(order.PharmacyId, ct);
        return pharmacy is not null && InScope(pharmacy.AreaId, who.Scopes) ? (order, pharmacy) : (null, null);
    }

    private async Task<DeskOrder> ViewAsync(Order order, PharmacyRef pharmacy, CancellationToken ct) =>
        new(order, pharmacy.Name, pharmacy.AreaId,
            (await store.GetTimelineAsync(order.Id, ct)).Select(t => new DeskTimelineEntry(t.FromStatus, t.ToStatus, t.At, t.ChangedBy, t.Reason)).ToList());

    public async Task<AdminResult<DeskOrder>> GetAsync(Guid id, DeskCaller who, CancellationToken ct = default)
    {
        var (order, pharmacy) = await LoadAsync(id, who, ct);
        return order is null ? NotFound : AdminResult<DeskOrder>.Ok(await ViewAsync(order, pharmacy!, ct));
    }

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    // ---------- lowering quantities ----------

    /// <summary>
    /// Sets the accepted quantity of some lines (0 takes a line out). Only while the order is requested, only downwards, and a reason is required.
    /// The totals are worked out again from the prices the order already holds.
    /// </summary>
    public async Task<AdminResult<DeskOrder>> EditQuantitiesAsync(Guid id, EditQuantitiesRequest r, DeskCaller who, CancellationToken ct = default)
    {
        var (order, pharmacy) = await LoadAsync(id, who, ct);
        if (order is null) return NotFound;
        var reason = Clean(r.Reason);
        if (reason is null) return AdminResult<DeskOrder>.Fail(AdminError.Invalid, "Say why the quantities are changed");
        if (reason.Length > MaxReason) return AdminResult<DeskOrder>.Fail(AdminError.Invalid, $"The reason is limited to {MaxReason} characters");
        if (r.Lines is not { Count: > 0 }) return AdminResult<DeskOrder>.Fail(AdminError.Invalid, "Nothing to change");
        if (r.Lines.Count > MaxEditLines) return AdminResult<DeskOrder>.Fail(AdminError.Invalid, $"At most {MaxEditLines} lines can be changed at once");
        if (order.Status != OrderStatus.Requested) return AdminResult<DeskOrder>.Fail(AdminError.Conflict, "Quantities can only be changed while the order is requested");

        var accepted = new Dictionary<Guid, int>();
        foreach (var e in r.Lines)
        {
            var line = order.Lines.FirstOrDefault(l => l.ProductId == e.ProductId);
            if (line is null) return AdminResult<DeskOrder>.Fail(AdminError.Invalid, "A product in the change is not part of this order");
            if (!accepted.TryAdd(e.ProductId, e.Qty)) return AdminResult<DeskOrder>.Fail(AdminError.Invalid, "A product appears twice in the change");
            if (e.Qty < 0 || e.Qty > line.QtyRequested) return AdminResult<DeskOrder>.Fail(AdminError.Invalid, "The accepted quantity must be between 0 and the quantity the pharmacy asked for");
        }
        // every other line keeps what it had
        foreach (var l in order.Lines) accepted.TryAdd(l.ProductId, l.QtyAccepted ?? l.QtyRequested);
        if (accepted.Values.All(q => q == 0)) return AdminResult<DeskOrder>.Fail(AdminError.Invalid, "At least one line must keep a quantity. Reject the order instead");

        var (totals, error) = OrderReprice.Compute(order, accepted);
        if (totals is null) return AdminResult<DeskOrder>.Fail(AdminError.Conflict, error!);
        if (!await store.SaveQuantitiesAsync(id, OrderStatus.Requested, accepted, totals, ct))
            return AdminResult<DeskOrder>.Fail(AdminError.Conflict, "The order changed while you were editing it. Refresh and check its status");

        try { await reservation.ResizeAsync(id, accepted.Where(a => a.Value > 0).Select(a => new ReservationLine(a.Key, a.Value)).ToList(), ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
        try
        {
            await audit.WriteAsync(new AuditRecord(who.UserId, "order.quantities_edited", "order", id.ToString(),
                BeforeJson: JsonSerializer.Serialize(new { order.Net, lines = order.Lines.Select(l => new { l.ProductId, qty = l.QtyAccepted ?? l.QtyRequested }) }),
                AfterJson: JsonSerializer.Serialize(new { Net = totals.Net, reason, lines = accepted.Select(a => new { ProductId = a.Key, qty = a.Value }) })), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
        var fresh = (await store.GetOrderAsync(id, ct))!;
        return AdminResult<DeskOrder>.Ok(await ViewAsync(fresh, pharmacy!, ct));
    }

    // ---------- decisions ----------

    /// <summary>Accepting moves the order to the warehouse queue. Lines the desk did not touch are accepted as requested.</summary>
    public Task<AdminResult<DeskOrder>> AcceptAsync(Guid id, DeskCaller who, CancellationToken ct = default) =>
        DecideAsync(id, OrderStatus.Accepted, null, requireReason: false, who, ct);

    public Task<AdminResult<DeskOrder>> RejectAsync(Guid id, DeskReasonRequest r, DeskCaller who, CancellationToken ct = default) =>
        DecideAsync(id, OrderStatus.Rejected, r.Reason, requireReason: true, who, ct);

    public Task<AdminResult<DeskOrder>> CancelAsync(Guid id, DeskReasonRequest r, DeskCaller who, CancellationToken ct = default) =>
        DecideAsync(id, OrderStatus.Cancelled, r.Reason, requireReason: false, who, ct);

    private async Task<AdminResult<DeskOrder>> DecideAsync(Guid id, string to, string? rawReason, bool requireReason, DeskCaller who, CancellationToken ct)
    {
        var (order, pharmacy) = await LoadAsync(id, who, ct);
        if (order is null) return NotFound;
        var reason = Clean(rawReason);
        if (requireReason && reason is null) return AdminResult<DeskOrder>.Fail(AdminError.Invalid, "A reason is required");
        if ((reason?.Length ?? 0) > MaxReason) return AdminResult<DeskOrder>.Fail(AdminError.Invalid, $"The reason is limited to {MaxReason} characters");

        // accepting is the desk's decision on a requested order; an awaiting order first needs its special discount decided, and a pre-order is not ready
        var allowed = to == OrderStatus.Accepted ? order.Status == OrderStatus.Requested : OrderStateMachine.CanMove(order.Status, to);
        if (!allowed) return AdminResult<DeskOrder>.Fail(AdminError.Conflict, $"An order that is {order.Status} cannot be {to}");
        if (!await store.TransitionAsync(id, order.Status, to, who.UserId, reason, ct, fillAccepted: to == OrderStatus.Accepted))
            return AdminResult<DeskOrder>.Fail(AdminError.Conflict, "The order changed while you were working on it. Refresh and check its status");

        // what follows must never undo the decision: the order has already moved
        if (to != OrderStatus.Accepted)
        {
            try { await reservation.ReleaseAsync(id, ct); } catch (Exception ex) when (ex is not OperationCanceledException) { }
        }
        try { await events.PublishAsync(new OrderStatusChanged(id, order.OrderNo, order.PharmacyId, order.Status, to, who.UserId, reason), ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
        var fresh = (await store.GetOrderAsync(id, ct))!;
        return AdminResult<DeskOrder>.Ok(await ViewAsync(fresh, pharmacy!, ct));
    }
}
