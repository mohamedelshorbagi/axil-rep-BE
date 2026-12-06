using System.Text.Json;
using AxilRep.Application.Admin;
using AxilRep.Application.Inventory;
using AxilRep.Application.Orders;

namespace AxilRep.Application.Fulfilment;

/// <summary>
/// The warehouse's order work: the queue of accepted orders, a pick plan, start preparing, send less than accepted (the rest becomes a pre-order),
/// and dispatch to a delivery rep with the stock taken out in the same step.
/// </summary>
public sealed class FulfilmentService(IOrderStore orders, IFulfilmentStore store, IInventoryStore inventory, IOrderEvents events, IAuditWriter audit)
{
    public const int MaxReason = 500, MaxLines = 100;
    private static readonly AdminResult<PickPlan> NotFound = AdminResult<PickPlan>.Fail(AdminError.NotFound, "Order not found");

    private static bool InWarehouse(string status) => status is OrderStatus.Accepted or OrderStatus.Preparing or OrderStatus.OnTheWay or OrderStatus.Delivered;

    public async Task<AdminResult<DeskOrderPage>> QueueAsync(string? status, int? skip, int? take, CancellationToken ct = default)
    {
        status ??= OrderStatus.Accepted;
        if (status is not (OrderStatus.Accepted or OrderStatus.Preparing or OrderStatus.OnTheWay or OrderStatus.Delivered))
            return AdminResult<DeskOrderPage>.Fail(AdminError.Invalid, "The warehouse works with accepted, preparing, ontheway and delivered orders");
        var (items, total) = await orders.ListDeskAsync(new DeskQuery(status, null, null, null, null, Math.Max(0, skip ?? 0), Math.Clamp(take ?? 20, 1, 100)), ct);
        return AdminResult<DeskOrderPage>.Ok(new DeskOrderPage(items, total));
    }

    public async Task<IReadOnlyList<DeliveryRep>> DeliveryRepsAsync(CancellationToken ct = default) => await store.ListDeliveryRepsAsync(ct);

    public async Task<AdminResult<PickPlan>> GetAsync(Guid id, CancellationToken ct = default)
    {
        var order = await orders.GetOrderAsync(id, ct);
        return order is null || !InWarehouse(order.Status) ? NotFound : AdminResult<PickPlan>.Ok(await PlanAsync(order, ct));
    }

    private async Task<PickPlan> PlanAsync(Order order, CancellationToken ct)
    {
        var pharmacy = await orders.GetPharmacyAsync(order.PharmacyId, ct);
        var lines = new List<PickLine>();
        foreach (var l in order.Lines.Where(l => (l.QtyAccepted ?? l.QtyRequested) > 0))
        {
            var qty = l.QtyAccepted ?? l.QtyRequested;
            var batches = (await inventory.ListBatchesAsync(l.ProductId, false, ct)).Where(b => !b.Expired).OrderBy(b => b.ExpiryDate).ThenBy(b => b.BatchNo).ToList();
            var parts = new List<PickPart>(); var left = qty;
            foreach (var b in batches)
            {
                if (left == 0) break;
                var take = Math.Min(left, b.Units);
                parts.Add(new PickPart(b.Id, b.BatchNo, b.ExpiryDate, take)); left -= take;
            }
            lines.Add(new PickLine(l.ProductId, l.Code, l.NameEn, l.NameAr, qty, qty, parts, left == 0));
        }
        var rep = await store.GetActiveRepAsync(order.Id, ct);
        return new PickPlan(order, pharmacy?.Name ?? "", lines, order.Status == OrderStatus.Preparing && lines.Count > 0 && lines.All(l => l.Covered), rep);
    }

    public async Task<AdminResult<PickPlan>> PrepareAsync(Guid id, Guid by, CancellationToken ct = default)
    {
        var order = await orders.GetOrderAsync(id, ct);
        if (order is null || !InWarehouse(order.Status)) return NotFound;
        if (order.Status == OrderStatus.Preparing) return AdminResult<PickPlan>.Ok(await PlanAsync(order, ct));   // pressing it twice changes nothing
        if (order.Status != OrderStatus.Accepted) return AdminResult<PickPlan>.Fail(AdminError.Conflict, $"An order that is {order.Status} cannot be prepared");
        if (!await orders.TransitionAsync(id, OrderStatus.Accepted, OrderStatus.Preparing, by, null, ct))
            return AdminResult<PickPlan>.Fail(AdminError.Conflict, "The order changed while you were working on it. Refresh and check its status");
        await PublishAsync(order, OrderStatus.Accepted, OrderStatus.Preparing, by, null, ct);
        return AdminResult<PickPlan>.Ok(await PlanAsync((await orders.GetOrderAsync(id, ct))!, ct));
    }

    public async Task<AdminResult<ShortPickResult>> ShortPickAsync(Guid id, ShortPickRequest r, Guid by, CancellationToken ct = default)
    {
        static AdminResult<ShortPickResult> Fail(AdminError e, string m) => AdminResult<ShortPickResult>.Fail(e, m);
        var order = await orders.GetOrderAsync(id, ct);
        if (order is null || !InWarehouse(order.Status)) return Fail(AdminError.NotFound, "Order not found");
        var reason = string.IsNullOrWhiteSpace(r.Reason) ? null : r.Reason.Trim();
        if (reason is null) return Fail(AdminError.Invalid, "Say why less is being sent");
        if (reason.Length > MaxReason) return Fail(AdminError.Invalid, $"The reason is limited to {MaxReason} characters");
        if (r.Lines is not { Count: > 0 }) return Fail(AdminError.Invalid, "Nothing to change");
        if (r.Lines.Count > MaxLines) return Fail(AdminError.Invalid, $"At most {MaxLines} lines can be changed at once");
        if (order.Status != OrderStatus.Preparing) return Fail(AdminError.Conflict, "Less can only be sent while the order is being prepared");

        var accepted = order.Lines.ToDictionary(l => l.ProductId, l => l.QtyAccepted ?? l.QtyRequested);
        var remainder = new Dictionary<Guid, int>();
        var seen = new HashSet<Guid>();
        foreach (var p in r.Lines)
        {
            if (!accepted.TryGetValue(p.ProductId, out var have)) return Fail(AdminError.Invalid, "A product in the change is not part of this order");
            if (!seen.Add(p.ProductId)) return Fail(AdminError.Invalid, "A product appears twice in the change");
            if (p.Qty < 0 || p.Qty > have) return Fail(AdminError.Invalid, "The quantity sent must be between 0 and the accepted quantity");
            if (p.Qty < have) { remainder[p.ProductId] = have - p.Qty; accepted[p.ProductId] = p.Qty; }
        }
        if (remainder.Count == 0) return Fail(AdminError.Invalid, "Nothing was lowered");
        if (accepted.Values.All(q => q == 0)) return Fail(AdminError.Invalid, "At least one line must still be sent. Ask the desk to reject or cancel the order instead");

        var (totals, error) = OrderReprice.Compute(order, accepted);
        if (totals is null) return Fail(AdminError.Conflict, error!);

        // the pre-order for what could not be sent: same prices and cash discount, no points, no special discount
        var priced = order.Lines.Where(l => remainder.ContainsKey(l.ProductId))
            .Select(l => new PricedLine(l.ProductId, l.Code, l.NameEn, l.NameAr, remainder[l.ProductId], l.UnitPrice, l.ProductDiscountPct, l.UnitNetPrice,
                l.UnitPrice * remainder[l.ProductId], l.UnitNetPrice * remainder[l.ProductId])).ToList();
        var gross = priced.Sum(l => l.LineGross); var sub = priced.Sum(l => l.LineNet);
        var cash = PriceEngine.Round(sub * order.CashDiscountPct / 100m);
        var pre = new NewOrder(Guid.NewGuid(), order.PharmacyId, null, order.PlacedByRep, order.Id, OrderStatus.Preorder, order.PaymentMethod, order.Note,
            new PriceBreakdown(priced, gross, gross - sub, sub, order.CashDiscountPct, cash, 0, 0m, sub - cash, false));

        if (!await store.ShortPickAsync(id, OrderStatus.Preparing, accepted, totals, pre, by, reason, ct))
            return Fail(AdminError.Conflict, "The order changed while you were working on it. Refresh and check its status");

        try
        {
            await audit.WriteAsync(new AuditRecord(by, "order.short_picked", "order", id.ToString(),
                BeforeJson: JsonSerializer.Serialize(new { order.Net }),
                AfterJson: JsonSerializer.Serialize(new { totals.Net, reason, preorder = pre.Id, lines = remainder.Select(x => new { ProductId = x.Key, short_ = x.Value }) })), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
        var child = (await orders.GetChildOrdersAsync(id, ct)).FirstOrDefault(c => c.Id == pre.Id);
        if (child is not null) await PublishAsync(child, OrderStatus.Preparing, OrderStatus.Preorder, by, "Part of your order is waiting for stock", ct);
        return AdminResult<ShortPickResult>.Ok(new ShortPickResult(await PlanAsync((await orders.GetOrderAsync(id, ct))!, ct), pre.Id));
    }

    public async Task<AdminResult<PickPlan>> DispatchAsync(Guid id, DispatchRequest r, Guid by, CancellationToken ct = default)
    {
        var order = await orders.GetOrderAsync(id, ct);
        if (order is null || !InWarehouse(order.Status)) return NotFound;
        var result = await store.DispatchAsync(id, r.DeliveryRepId, by, ct);
        switch (result.Outcome)
        {
            case DispatchOutcome.WrongStatus: return AdminResult<PickPlan>.Fail(AdminError.Conflict, $"An order that is {order.Status} cannot be dispatched");
            case DispatchOutcome.WrongRep: return AdminResult<PickPlan>.Fail(AdminError.Conflict, "This order was already dispatched to another delivery rep");
            case DispatchOutcome.RepNotFound: return AdminResult<PickPlan>.Fail(AdminError.Invalid, "The delivery rep was not found");
            case DispatchOutcome.NotEnoughStock:
                return AdminResult<PickPlan>.Fail(AdminError.Conflict, "Not enough sellable stock to send the whole order. Send less (the rest becomes a pre-order) or receive stock first");
        }
        var fresh = (await orders.GetOrderAsync(id, ct))!;
        if (result.Outcome == DispatchOutcome.Dispatched)
        {
            try { await audit.WriteAsync(new AuditRecord(by, "order.dispatched", "order", id.ToString(), AfterJson: JsonSerializer.Serialize(new { deliveryRepId = r.DeliveryRepId })), ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { }
            await PublishAsync(order, OrderStatus.Preparing, OrderStatus.OnTheWay, by, null, ct);
        }
        return AdminResult<PickPlan>.Ok(await PlanAsync(fresh, ct));
    }

    private async Task PublishAsync(Order order, string from, string to, Guid by, string? reason, CancellationToken ct)
    {
        // the order has already moved; telling the pharmacy is best effort
        try { await events.PublishAsync(new OrderStatusChanged(order.Id, order.OrderNo, order.PharmacyId, from, to, by, reason), ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
    }
}
