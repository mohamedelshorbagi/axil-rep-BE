using System.Text.Json;
using AxilRep.Application.Admin;
using AxilRep.Application.Inventory;
using AxilRep.Application.Orders;

namespace AxilRep.Application.Returns;

/// <summary>
/// Returns of expired stock. A pharmacy (or staff for it) submits; tele sales approves with a replacement per line (a free replacement order that goes through normal delivery)
/// or rejects with a reason; the warehouse receives the goods as sellable (back into stock, logged) or damaged (recorded, not added to stock).
/// </summary>
public sealed class ReturnService(IReturnStore store, IOrderStore orders, IStockReservation reservation, IInventoryStore inventory, IOrderEvents events)
{
    public const int MaxLines = 50, MaxQty = 100_000, MaxNote = 500, MaxBatch = 100;
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static AdminResult<T> Fail<T>(AdminError e, string m) => AdminResult<T>.Fail(e, m);
    private static string Json(object o) => JsonSerializer.Serialize(o, Web);
    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private async Task<AdminResult<PharmacyRef>> PharmacyForAsync(Guid? requested, ReturnCaller who, CancellationToken ct)
    {
        var own = await orders.GetPharmacyForUserAsync(who.UserId, ct);
        if (requested is { } id && id != own?.Id)
        {
            if (!who.CanActForPharmacy) return Fail<PharmacyRef>(AdminError.Forbidden, "You cannot return goods for another pharmacy.");
            var p = await orders.GetPharmacyAsync(id, ct);
            if (p is null) return Fail<PharmacyRef>(AdminError.NotFound, "Pharmacy not found.");
            return OrderDeskService.InScope(p.AreaId, who.Scopes) ? AdminResult<PharmacyRef>.Ok(p) : Fail<PharmacyRef>(AdminError.Forbidden, "This pharmacy is outside your scope.");
        }
        return own is null ? Fail<PharmacyRef>(AdminError.Forbidden, "Name a pharmacy, or sign in with a pharmacy account.") : AdminResult<PharmacyRef>.Ok(own);
    }

    public async Task<AdminResult<ReturnView>> SubmitAsync(SubmitReturnRequest r, ReturnCaller who, string? ip, CancellationToken ct = default)
    {
        var ph = await PharmacyForAsync(r.PharmacyId, who, ct);
        if (!ph.Succeeded) return Fail<ReturnView>(ph.Error!.Value, ph.Message!);
        if (!ph.Value!.Active) return Fail<ReturnView>(AdminError.Invalid, "This pharmacy is not active.");
        var note = Blank(r.Note);
        if ((note?.Length ?? 0) > MaxNote) return Fail<ReturnView>(AdminError.Invalid, $"The note is limited to {MaxNote} characters.");
        var lines = r.Lines ?? [];
        if (lines.Count == 0) return Fail<ReturnView>(AdminError.Invalid, "Add at least one product to return.");
        if (lines.Count > MaxLines) return Fail<ReturnView>(AdminError.Invalid, $"At most {MaxLines} lines.");
        var clean = new List<NewReturnLine>();
        foreach (var l in lines)
        {
            var batch = Blank(l.BatchNo);
            if (l.Quantity < 1 || l.Quantity > MaxQty) return Fail<ReturnView>(AdminError.Invalid, "Quantity must be between 1 and 100000.");
            if ((batch?.Length ?? 0) > MaxBatch) return Fail<ReturnView>(AdminError.Invalid, "Batch number is too long.");
            if (!clean.All(c => c.ProductId != l.ProductId || !string.Equals(c.BatchNo, batch, StringComparison.OrdinalIgnoreCase)))
                return Fail<ReturnView>(AdminError.Invalid, "The same product and batch appear twice.");
            clean.Add(new NewReturnLine(l.ProductId, l.Quantity, l.ExpiryDate, batch));
        }
        var products = (await orders.GetProductsAsync(clean.Select(c => c.ProductId).Distinct().ToList(), ct)).ToDictionary(p => p.Id);
        if (clean.Any(c => !products.TryGetValue(c.ProductId, out var p) || !p.Active)) return Fail<ReturnView>(AdminError.Invalid, "Some products are not available.");
        if (r.OrderId is { } oid)
        {
            var order = await orders.GetOrderAsync(oid, ct);
            if (order is null || order.PharmacyId != ph.Value.Id) return Fail<ReturnView>(AdminError.Invalid, "That order does not belong to this pharmacy.");
        }
        var onBehalf = ph.Value.UserId != who.UserId;   // staff acting for the pharmacy, not the pharmacy itself
        var id = await store.CreateAsync(new NewReturn(ph.Value.Id, r.OrderId, who.UserId, note, clean),
            new AuditRecord(who.UserId, onBehalf ? "return.submit_on_behalf" : "return.submit", "return_request", null,
                AfterJson: Json(new { pharmacyId = ph.Value.Id, actorUserId = who.UserId, lines = clean.Count }), Ip: ip, OnBehalfOfUserId: onBehalf ? ph.Value.UserId : null), ct);
        return AdminResult<ReturnView>.Ok((await store.GetAsync(id, ct))!);
    }

    private async Task<bool> CanSeeAsync(ReturnView v, ReturnCaller who, bool desk, CancellationToken ct)
    {
        if (desk) return OrderDeskService.InScope(v.PharmacyAreaId, who.Scopes);
        var own = await orders.GetPharmacyForUserAsync(who.UserId, ct);
        if (own?.Id == v.PharmacyId) return true;
        return who.CanActForPharmacy && OrderDeskService.InScope(v.PharmacyAreaId, who.Scopes);
    }

    public async Task<AdminResult<ReturnView>> GetAsync(Guid id, ReturnCaller who, bool desk, CancellationToken ct = default)
    {
        var v = await store.GetAsync(id, ct);
        return v is null || !await CanSeeAsync(v, who, desk, ct) ? Fail<ReturnView>(AdminError.NotFound, "Return not found.") : AdminResult<ReturnView>.Ok(v);
    }

    /// <summary>The desk lists the returns of its areas; a pharmacy lists its own; staff for pharmacies pass pharmacyId.</summary>
    public async Task<AdminResult<ReturnPage>> ListAsync(ReturnQuery q, ReturnCaller who, bool desk, CancellationToken ct = default)
    {
        if (q.Status is not null && q.Status is not (ReturnStatus.Submitted or ReturnStatus.Approved or ReturnStatus.Rejected or ReturnStatus.Received))
            return Fail<ReturnPage>(AdminError.Invalid, "Unknown status.");
        var query = q with { Skip = Math.Max(0, q.Skip), Take = Math.Clamp(q.Take, 1, 100) };
        if (desk) return AdminResult<ReturnPage>.Ok(await store.ListAsync(query, new ReturnFilter(OrderDeskService.AreasOf(new DeskCaller(who.UserId, who.Scopes)), null), ct));
        var ph = await PharmacyForAsync(q.PharmacyId, who, ct);
        return ph.Succeeded ? AdminResult<ReturnPage>.Ok(await store.ListAsync(query with { PharmacyId = null }, new ReturnFilter(null, ph.Value!.Id), ct)) : Fail<ReturnPage>(ph.Error!.Value, ph.Message!);
    }

    public async Task<AdminResult<ReturnView>> DecideAsync(Guid id, DecideReturnRequest d, ReturnCaller who, string? ip, CancellationToken ct = default)
    {
        var v = await store.GetAsync(id, ct);
        if (v is null || !await CanSeeAsync(v, who, true, ct)) return Fail<ReturnView>(AdminError.NotFound, "Return not found.");
        if (v.Status != ReturnStatus.Submitted) return Fail<ReturnView>(AdminError.Conflict, "That return was already decided.");
        var reason = Blank(d.Reason);
        if ((reason?.Length ?? 0) > MaxNote) return Fail<ReturnView>(AdminError.Invalid, $"The reason is limited to {MaxNote} characters.");

        if (!d.Approve)
        {
            if (reason is null) return Fail<ReturnView>(AdminError.Invalid, "A reason is required to reject.");
            var rej = await store.DecideAsync(id, false, who.UserId, reason, [], null, new AuditRecord(who.UserId, "return.reject", "return_request", id.ToString(), AfterJson: Json(new { reason }), Ip: ip), ct);
            return await AfterDecideAsync(id, rej, ct);
        }

        // replacement per line: same product and quantity unless tele sales chose otherwise; quantity 0 = none
        var choices = (d.Replacements ?? []).ToDictionary(c => c.LineId);
        if (choices.Keys.Any(k => v.Lines.All(l => l.Id != k))) return Fail<ReturnView>(AdminError.Invalid, "A replacement names a line that is not in this return.");
        var plan = new List<LineReplacement>();
        foreach (var l in v.Lines)
        {
            choices.TryGetValue(l.Id, out var c);
            var qty = c?.Quantity ?? l.Quantity;
            if (qty < 0 || qty > MaxQty) return Fail<ReturnView>(AdminError.Invalid, "Replacement quantity must be between 0 and 100000.");
            if (qty > 0) plan.Add(new LineReplacement(l.Id, c?.ProductId ?? l.ProductId, qty));
        }
        var prods = (await orders.GetProductsAsync(plan.Select(p => p.ProductId).Distinct().ToList(), ct)).ToDictionary(p => p.Id);
        if (plan.Any(p => !prods.TryGetValue(p.ProductId, out var pr) || !pr.Active)) return Fail<ReturnView>(AdminError.Invalid, "A replacement product is not available.");

        Guid? orderId = null;
        if (plan.Count > 0)
        {
            var need = plan.GroupBy(p => p.ProductId).ToDictionary(g => g.Key, g => g.Sum(x => x.Quantity));
            var free = await inventory.GetAvailableAsync(need.Keys.ToList(), ct);
            var short1 = need.Where(n => !free.TryGetValue(n.Key, out var f) || f < n.Value).Select(n => prods[n.Key].Code).ToList();
            if (short1.Count > 0) return Fail<ReturnView>(AdminError.Conflict, "Not enough stock for the replacement: " + string.Join(", ", short1));
            orderId = Guid.NewGuid();
            await orders.PlaceAsync([ReplacementOrder(orderId.Value, v, who.UserId, need, prods)], ct);
            await reservation.ReserveAsync(orderId.Value, need.Select(n => new ReservationLine(n.Key, n.Value)).ToList(), ct);
        }

        var audit = new AuditRecord(who.UserId, "return.approve", "return_request", id.ToString(), AfterJson: Json(new { replacements = plan, orderId }), Ip: ip);
        var outcome = await store.DecideAsync(id, true, who.UserId, null, plan, orderId, audit, ct);
        if (outcome != ReturnOutcome.Ok && orderId is { } lost)
        {
            // someone decided first: undo the replacement order
            await orders.TransitionAsync(lost, OrderStatus.Requested, OrderStatus.Cancelled, who.UserId, "Return was decided elsewhere", ct);
            await reservation.ReleaseAsync(lost, ct);
        }
        else if (orderId is { } placed && await orders.TransitionAsync(placed, OrderStatus.Requested, OrderStatus.Accepted, who.UserId, $"Replacement for return #{v.ReturnNo}", ct, fillAccepted: true))
        {
            await events.PublishAsync(new OrderStatusChanged(placed, (await orders.GetOrderAsync(placed, ct))!.OrderNo, v.PharmacyId, OrderStatus.Requested, OrderStatus.Accepted, who.UserId, null), ct);
        }
        return await AfterDecideAsync(id, outcome, ct);
    }

    private async Task<AdminResult<ReturnView>> AfterDecideAsync(Guid id, ReturnOutcome o, CancellationToken ct) => o switch
    {
        ReturnOutcome.NotFound => Fail<ReturnView>(AdminError.NotFound, "Return not found."),
        ReturnOutcome.WrongStatus => Fail<ReturnView>(AdminError.Conflict, "That return was already decided."),
        _ => AdminResult<ReturnView>.Ok((await store.GetAsync(id, ct))!)
    };

    /// <summary>A replacement is free: the list price is kept on the line with a 100% product discount, so the order shows what was given and costs nothing.</summary>
    private static NewOrder ReplacementOrder(Guid id, ReturnView v, Guid by, IReadOnlyDictionary<Guid, int> need, IReadOnlyDictionary<Guid, Catalog.Product> prods)
    {
        var lines = need.Select(n =>
        {
            var p = prods[n.Key]; var gross = p.PharmacyPrice * n.Value;
            return new PricedLine(p.Id, p.Code, p.NameEn, p.NameAr, n.Value, p.PharmacyPrice, 100m, 0m, gross, 0m);
        }).ToList();
        var total = lines.Sum(l => l.LineGross);
        var price = new PriceBreakdown(lines, total, total, 0m, 0m, 0m, 0, 0m, 0m, false);
        return new NewOrder(id, v.PharmacyId, by, true, null, OrderStatus.Requested, PaymentMethod.Cash, $"Replacement for return #{v.ReturnNo}", price);
    }

    public async Task<AdminResult<ReturnView>> ReceiveAsync(Guid id, ReceiveReturnRequest r, ReturnCaller who, string? ip, CancellationToken ct = default)
    {
        var v = await store.GetAsync(id, ct);
        if (v is null) return Fail<ReturnView>(AdminError.NotFound, "Return not found.");
        if (v.Status != ReturnStatus.Approved) return Fail<ReturnView>(AdminError.Conflict, "Only an approved return can be received.");
        var given = (r.Lines ?? []).ToDictionary(l => l.LineId);
        if (given.Count != (r.Lines?.Count ?? 0) || given.Count != v.Lines.Count || v.Lines.Any(l => !given.ContainsKey(l.Id)))
            return Fail<ReturnView>(AdminError.Invalid, "Say what was found for every line of the return.");
        var receipts = new List<LineReceipt>();
        foreach (var l in v.Lines)
        {
            var g = given[l.Id];
            if (g.Condition is not (ReceivedCondition.Sellable or ReceivedCondition.Damaged)) return Fail<ReturnView>(AdminError.Invalid, "Condition must be sellable or damaged.");
            if (g.Quantity < 0 || g.Quantity > l.Quantity) return Fail<ReturnView>(AdminError.Invalid, "Received quantity cannot be more than was returned.");
            receipts.Add(new LineReceipt(l.Id, g.Condition, g.Quantity));
        }
        var note = Blank(r.Note);
        var outcome = await store.ReceiveAsync(id, who.UserId, receipts, new AuditRecord(who.UserId, "return.receive", "return_request", id.ToString(), AfterJson: Json(new { receipts }), Ip: ip), ct);
        if (outcome != ReturnOutcome.Ok) return await AfterDecideAsync(id, outcome, ct);

        // sellable goods go back into stock and the movement is logged; damaged goods are recorded on the return only
        foreach (var rc in receipts.Where(x => x.Condition == ReceivedCondition.Sellable && x.Quantity > 0))
        {
            var l = v.Lines.First(x => x.Id == rc.LineId);
            var existing = l.BatchNo is null ? null : (await inventory.ListBatchesAsync(l.ProductId, true, ct)).FirstOrDefault(b => string.Equals(b.BatchNo, l.BatchNo, StringComparison.OrdinalIgnoreCase) && b.ExpiryDate == l.ExpiryDate);
            var text = note ?? $"Return #{v.ReturnNo}";
            if (existing is not null) await inventory.ReturnInAsync(existing.Id, rc.Quantity, who.UserId, "return", id, text, ct);
            else
            {
                var res = await inventory.ReceiveAsync(l.ProductId, l.BatchNo ?? $"RET-{v.ReturnNo}", l.ExpiryDate, rc.Quantity, who.UserId, text, ct);
                // a batch with that number exists with another expiry date: keep the returned goods apart under a return batch
                if (res.Outcome == ReceiveOutcome.ExpiryMismatch)
                    await inventory.ReceiveAsync(l.ProductId, $"RET-{v.ReturnNo}-{l.Id.ToString("N")[..4]}", l.ExpiryDate, rc.Quantity, who.UserId, text, ct);
            }
        }
        return AdminResult<ReturnView>.Ok((await store.GetAsync(id, ct))!);
    }
}
