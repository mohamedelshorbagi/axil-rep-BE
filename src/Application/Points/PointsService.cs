using System.Text.Json;
using AxilRep.Application.Admin;
using AxilRep.Application.Notifications;
using AxilRep.Application.Orders;
using AxilRep.Application.Pricing;

namespace AxilRep.Application.Points;

/// <summary>
/// Loyalty points. The ledger only grows: orders and approved supplier invoices earn (1 point per EGP 10 of the net paid), a checkout redeems, unspent points lapse after the company's number of months,
/// and a person with the right can adjust with a reason. Rates come from the pricing rules, never from code. A pharmacy sees only its own points; staff act for a pharmacy inside their areas.
/// </summary>
public sealed class PointsService(IPointsStore store, IOrderStore orders, PricingService pricing, NotificationService notify, TimeProvider clock)
{
    public const int MaxNote = 500, MaxName = 200, MaxInvoiceNo = 100;
    public const decimal MaxInvoiceAmount = 100_000_000m;
    private static AdminResult<T> Fail<T>(AdminError e, string m) => AdminResult<T>.Fail(e, m);
    private static string Json(object o) => JsonSerializer.Serialize(o, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private async Task<PointsRates> RatesAsync(CancellationToken ct)
    {
        var s = await pricing.GetSnapshotAsync(ct);
        return new PointsRates(s.EgpPerPoint, s.PointValueEgp, s.PointsExpiryMonths);
    }

    public static int PointsFor(decimal egp, decimal egpPerPoint) => egpPerPoint <= 0 || egp <= 0 ? 0 : (int)Math.Floor(egp / egpPerPoint);

    private async Task<AdminResult<PharmacyRef>> PharmacyForAsync(Guid? requested, PointsCaller who, CancellationToken ct)
    {
        var own = await orders.GetPharmacyForUserAsync(who.UserId, ct);
        if (requested is { } id && id != own?.Id)
        {
            if (!who.CanActForPharmacy && !who.CanManage) return Fail<PharmacyRef>(AdminError.Forbidden, "You cannot act for another pharmacy.");
            var p = await orders.GetPharmacyAsync(id, ct);
            if (p is null) return Fail<PharmacyRef>(AdminError.NotFound, "Pharmacy not found.");
            return OrderDeskService.InScope(p.AreaId, who.Scopes) ? AdminResult<PharmacyRef>.Ok(p) : Fail<PharmacyRef>(AdminError.Forbidden, "This pharmacy is outside your scope.");
        }
        return own is null ? Fail<PharmacyRef>(AdminError.Forbidden, "Name a pharmacy, or sign in with a pharmacy account.") : AdminResult<PharmacyRef>.Ok(own);
    }

    public async Task<AdminResult<PointsSummary>> SummaryAsync(Guid? pharmacyId, PointsCaller who, CancellationToken ct = default)
    {
        var ph = await PharmacyForAsync(pharmacyId, who, ct);
        if (!ph.Succeeded) return Fail<PointsSummary>(ph.Error!.Value, ph.Message!);
        var r = await RatesAsync(ct); var bal = await store.BalanceAsync(ph.Value!.Id, ct);
        return AdminResult<PointsSummary>.Ok(new(ph.Value.Id, bal, bal * r.PointValueEgp, r.EgpPerPoint, r.PointValueEgp, r.ExpiryMonths, await store.NextExpiryAsync(ph.Value.Id, clock.GetUtcNow(), ct)));
    }

    public async Task<AdminResult<LedgerPage>> LedgerAsync(Guid? pharmacyId, int skip, int take, PointsCaller who, CancellationToken ct = default)
    {
        var ph = await PharmacyForAsync(pharmacyId, who, ct);
        return ph.Succeeded ? AdminResult<LedgerPage>.Ok(await store.LedgerAsync(ph.Value!.Id, Math.Max(0, skip), Math.Clamp(take, 1, 100), ct)) : Fail<LedgerPage>(ph.Error!.Value, ph.Message!);
    }

    public async Task<AdminResult<PointsSummary>> AdjustAsync(AdjustPointsRequest r, PointsCaller who, string? ip, CancellationToken ct = default)
    {
        if (!who.CanManage) return Fail<PointsSummary>(AdminError.Forbidden, "Only a manager adjusts points.");
        var note = Blank(r.Note);
        if (r.Points == 0 || Math.Abs((long)r.Points) > 1_000_000) return Fail<PointsSummary>(AdminError.Invalid, "Points must be a non-zero whole number up to 1,000,000.");
        if (note is null || note.Length > MaxNote) return Fail<PointsSummary>(AdminError.Invalid, $"A reason of up to {MaxNote} characters is required.");
        var ph = await PharmacyForAsync(r.PharmacyId, who, ct);
        if (!ph.Succeeded) return Fail<PointsSummary>(ph.Error!.Value, ph.Message!);
        var audit = new AuditRecord(who.UserId, "points.adjust", "pharmacy", ph.Value!.Id.ToString(), AfterJson: Json(new { r.Points, note }), Ip: ip);
        if (await store.AdjustAsync(ph.Value.Id, r.Points, note, who.UserId, audit, ct) == AdjustOutcome.WouldGoBelowZero)
            return Fail<PointsSummary>(AdminError.Conflict, "The balance cannot go below zero.");
        return await SummaryAsync(ph.Value.Id, who, ct);
    }

    /// <summary>Called when an order is delivered. Safe to call twice: an order earns once.</summary>
    public async Task EarnForOrderAsync(Guid orderId, CancellationToken ct = default)
    {
        var order = await orders.GetOrderAsync(orderId, ct);
        if (order is null || order.Status != OrderStatus.Delivered) return;
        var rates = await RatesAsync(ct);
        var points = PointsFor(order.Net, rates.EgpPerPoint);
        if (points <= 0) return;
        if (await store.EarnForOrderAsync(order.PharmacyId, orderId, points, clock.GetUtcNow().AddMonths(rates.ExpiryMonths), ct))
            await TellAsync(order.PharmacyId, "points.earned", new() { ["points"] = points.ToString(), ["order"] = $"#{order.OrderNo}" }, "order", orderId, ct);
    }

    public async Task RefundForOrderAsync(Guid orderId, CancellationToken ct = default)
    {
        var order = await orders.GetOrderAsync(orderId, ct);
        if (order is null || order.PointsUsed <= 0) return;
        var back = await store.RefundOrderAsync(order.PharmacyId, orderId, ct);
        if (back > 0) await TellAsync(order.PharmacyId, "points.refunded", new() { ["points"] = back.ToString(), ["order"] = $"#{order.OrderNo}" }, "order", orderId, ct);
    }

    /// <summary>The daily expiry job (a scheduler or the manager's button calls it).</summary>
    public async Task<AdminResult<ExpireResult>> ExpireDueAsync(PointsCaller? who, string? ip, CancellationToken ct = default)
    {
        if (who is { CanManage: false }) return Fail<ExpireResult>(AdminError.Forbidden, "Only a manager runs the expiry.");
        return AdminResult<ExpireResult>.Ok(await store.ExpireDueAsync(clock.GetUtcNow(), ct));
    }

    private async Task TellAsync(Guid pharmacyId, string type, Dictionary<string, string> args, string refType, Guid refId, CancellationToken ct)
    {
        try
        {
            var rcp = await orders.GetPharmacyRecipientAsync(pharmacyId, ct);
            if (rcp?.UserId is not { } uid) return;
            var phone = await orders.GetPharmacyPhoneAsync(pharmacyId, ct);
            await notify.NotifyAsync(new NotifyRequest(uid, type, args, rcp.Value.Locale, refType, refId, phone, pharmacyId), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { /* a failed notice never undoes the points */ }
    }

    // ---- supplier invoices ------------------------------------------------------------------------------------------------------------------

    public async Task<AdminResult<InvoiceView>> SubmitInvoiceAsync(SubmitInvoiceRequest r, PointsCaller who, string? ip, CancellationToken ct = default)
    {
        var supplier = Blank(r.SupplierName); var no = Blank(r.InvoiceNo);
        if (supplier is null || supplier.Length > MaxName) return Fail<InvoiceView>(AdminError.Invalid, $"Supplier name is required (up to {MaxName} characters).");
        if (no is null || no.Length > MaxInvoiceNo) return Fail<InvoiceView>(AdminError.Invalid, $"Invoice number is required (up to {MaxInvoiceNo} characters).");
        if (r.Amount <= 0 || r.Amount > MaxInvoiceAmount || decimal.Round(r.Amount, 2) != r.Amount) return Fail<InvoiceView>(AdminError.Invalid, "Amount must be above zero with at most two decimals.");
        if (r.InvoiceDate > DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime).AddDays(1)) return Fail<InvoiceView>(AdminError.Invalid, "The invoice date cannot be in the future.");
        var ph = await PharmacyForAsync(r.PharmacyId, who, ct);
        if (!ph.Succeeded) return Fail<InvoiceView>(ph.Error!.Value, ph.Message!);
        if (!ph.Value!.Active) return Fail<InvoiceView>(AdminError.Invalid, "This pharmacy is not active.");
        if (!await store.InvoiceFileUsableAsync(r.FileId, ct)) return Fail<InvoiceView>(AdminError.Invalid, "The invoice file was not found or is already used.");
        var id = Guid.NewGuid();
        var created = await store.CreateInvoiceAsync(new(id, ph.Value.Id, supplier, no, r.InvoiceDate, r.Amount, r.FileId),
            new AuditRecord(who.UserId, "invoice.submit", "supplier_invoice", id.ToString(), AfterJson: Json(new { pharmacyId = ph.Value.Id, supplier, no, r.Amount }), Ip: ip), ct);
        if (created is null) return Fail<InvoiceView>(AdminError.Conflict, "The invoice file is already used.");
        return AdminResult<InvoiceView>.Ok((await store.GetInvoiceAsync(created.Value, ct))!);   // Duplicates tells the screen to warn; the invoice is still saved
    }

    private async Task<bool> SeesAsync(InvoiceView v, PointsCaller who, bool desk, CancellationToken ct)
    {
        if (desk) return who.CanManage && OrderDeskService.InScope(v.PharmacyAreaId, who.Scopes);
        var own = await orders.GetPharmacyForUserAsync(who.UserId, ct);
        if (own?.Id == v.PharmacyId) return true;
        return who.CanActForPharmacy && OrderDeskService.InScope(v.PharmacyAreaId, who.Scopes);
    }

    public async Task<AdminResult<InvoicePage>> ListInvoicesAsync(InvoiceQuery q, PointsCaller who, bool desk, CancellationToken ct = default)
    {
        if (q.Status is not null && q.Status is not ("submitted" or "approved" or "rejected")) return Fail<InvoicePage>(AdminError.Invalid, "Unknown status.");
        var query = q with { Skip = Math.Max(0, q.Skip), Take = Math.Clamp(q.Take, 1, 100) };
        if (desk)
        {
            if (!who.CanManage) return Fail<InvoicePage>(AdminError.Forbidden, "Only a manager reviews invoices.");
            return AdminResult<InvoicePage>.Ok(await store.ListInvoicesAsync(query, new InvoiceFilter(OrderDeskService.AreasOf(new DeskCaller(who.UserId, who.Scopes)), null), ct));
        }
        var ph = await PharmacyForAsync(q.PharmacyId, who, ct);
        return ph.Succeeded ? AdminResult<InvoicePage>.Ok(await store.ListInvoicesAsync(query with { PharmacyId = null }, new InvoiceFilter(null, ph.Value!.Id), ct)) : Fail<InvoicePage>(ph.Error!.Value, ph.Message!);
    }

    public async Task<AdminResult<InvoiceView>> GetInvoiceAsync(Guid id, PointsCaller who, bool desk, CancellationToken ct = default)
    {
        var v = await store.GetInvoiceAsync(id, ct);
        return v is null || !await SeesAsync(v, who, desk, ct) ? Fail<InvoiceView>(AdminError.NotFound, "Invoice not found.") : AdminResult<InvoiceView>.Ok(v);
    }

    public async Task<AdminResult<InvoiceView>> DecideInvoiceAsync(Guid id, DecideInvoiceRequest d, PointsCaller who, string? ip, CancellationToken ct = default)
    {
        if (!who.CanManage) return Fail<InvoiceView>(AdminError.Forbidden, "Only a manager decides an invoice.");
        var reason = Blank(d.Reason);
        if (!d.Approve && reason is null) return Fail<InvoiceView>(AdminError.Invalid, "A reason is required to reject.");
        if ((reason?.Length ?? 0) > MaxNote) return Fail<InvoiceView>(AdminError.Invalid, $"The reason is limited to {MaxNote} characters.");
        var v = await store.GetInvoiceAsync(id, ct);
        if (v is null || !await SeesAsync(v, who, true, ct)) return Fail<InvoiceView>(AdminError.NotFound, "Invoice not found.");
        var rates = await RatesAsync(ct);
        var points = d.Approve ? PointsFor(v.Amount, rates.EgpPerPoint) : 0;
        var audit = new AuditRecord(who.UserId, d.Approve ? "invoice.approve" : "invoice.reject", "supplier_invoice", id.ToString(), AfterJson: Json(new { reason, points }), Ip: ip);
        var outcome = await store.DecideInvoiceAsync(id, d.Approve, who.UserId, d.Approve ? null : reason, points, clock.GetUtcNow().AddMonths(rates.ExpiryMonths), audit, ct);
        if (outcome == InvoiceOutcome.NotFound) return Fail<InvoiceView>(AdminError.NotFound, "Invoice not found.");
        if (outcome == InvoiceOutcome.NotSubmitted) return Fail<InvoiceView>(AdminError.Conflict, "That invoice was already decided.");
        if (d.Approve && points > 0) await TellAsync(v.PharmacyId, "points.invoice_approved", new() { ["points"] = points.ToString(), ["invoice"] = v.InvoiceNo }, "supplier_invoice", id, ct);
        if (!d.Approve) await TellAsync(v.PharmacyId, "points.invoice_rejected", new() { ["invoice"] = v.InvoiceNo, ["reason"] = reason! }, "supplier_invoice", id, ct);
        return AdminResult<InvoiceView>.Ok((await store.GetInvoiceAsync(id, ct))!);
    }
}

/// <summary>Order events also move points: a delivered order earns, a cancelled or rejected one gives back what it redeemed. The notification path still runs if points fail.</summary>
public sealed class PointsOrderEvents(IOrderEvents inner, PointsService points) : IOrderEvents
{
    public async Task PublishAsync(OrderStatusChanged e, CancellationToken ct = default)
    {
        try
        {
            if (e.To == OrderStatus.Delivered) await points.EarnForOrderAsync(e.OrderId, ct);
            else if (e.To is OrderStatus.Cancelled or OrderStatus.Rejected) await points.RefundForOrderAsync(e.OrderId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { /* never block the order; earning is idempotent, so it can be re-run for this order */ }
        await inner.PublishAsync(e, ct);
    }
}
