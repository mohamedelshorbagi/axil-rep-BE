using AxilRep.Application.Fulfilment;
using AxilRep.Application.Inventory;
using AxilRep.Application.Orders;
using AxilRep.Infrastructure.Inventory;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Infrastructure.Fulfilment;

public sealed class EfFulfilmentStore(AxilDbContext db, EfInventoryStore inventory) : IFulfilmentStore
{
    public async Task<IReadOnlyList<DeliveryRep>> ListDeliveryRepsAsync(CancellationToken ct = default) =>
        await db.Database.SqlQuery<DeliveryRep>($"""
            SELECT u.id AS "Id", u.full_name AS "FullName", u.phone AS "Phone"
            FROM app_user u
            WHERE u.is_active AND EXISTS (SELECT 1 FROM user_role ur JOIN role r ON r.id = ur.role_id WHERE ur.user_id = u.id AND r.code = 'sales_rep')
            ORDER BY u.full_name, u.id
            """).ToListAsync(ct);

    public async Task<Guid?> GetActiveRepAsync(Guid orderId, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQuery<Guid>($"""SELECT assigned_to AS "Value" FROM delivery_assignment WHERE order_id = {orderId} AND status <> 'cancelled'""").ToListAsync(ct);
        return rows.Count == 0 ? null : rows[0];
    }

    public async Task<bool> ShortPickAsync(Guid orderId, string expectedStatus, IReadOnlyDictionary<Guid, int> accepted, OrderTotals t, NewOrder? pre, Guid? by, string? reason, CancellationToken ct = default)
    {
        // the reason is kept in the audit log by the service
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // the status check is part of the update, so two people cannot both change the same order
        var saved = await db.Orders.Where(o => o.Id == orderId && o.Status == expectedStatus)
            .ExecuteUpdateAsync(u => u.SetProperty(o => o.GrossTotal, t.Gross).SetProperty(o => o.ProductDiscountTotal, t.ProductDiscount)
                .SetProperty(o => o.CashDiscountAmount, t.CashDiscount).SetProperty(o => o.NetTotal, t.Net), ct);
        if (saved == 0) return false;
        foreach (var (productId, qty) in accepted)
            await db.OrderLines.Where(l => l.OrderId == orderId && l.ProductId == productId).ExecuteUpdateAsync(u => u.SetProperty(l => l.QtyAccepted, qty), ct);

        if (pre is not null)
        {
            db.Orders.Add(new CustomerOrderRow
            {
                Id = pre.Id, PharmacyId = pre.PharmacyId, PlacedBy = pre.PlacedBy, PlacedByRep = pre.PlacedByRep, ParentOrderId = pre.ParentOrderId,
                Status = pre.Status, PaymentMethod = pre.PaymentMethod, Note = pre.Note,
                GrossTotal = pre.Price.Gross, ProductDiscountTotal = pre.Price.ProductDiscount, CashDiscountPct = pre.Price.CashDiscountPct,
                CashDiscountAmount = pre.Price.CashDiscount, PointsUsed = 0, PointsValue = 0, NetTotal = pre.Price.Net
            });
            await db.SaveChangesAsync(ct);
            foreach (var l in pre.Price.Lines)
                db.OrderLines.Add(new OrderLineRow { Id = Guid.NewGuid(), OrderId = pre.Id, ProductId = l.ProductId, QtyRequested = l.Qty, UnitPrice = l.UnitPrice, ProductDiscountPct = l.ProductDiscountPct, UnitNetPrice = l.UnitNetPrice });
            db.OrderStatusHistory.Add(new OrderStatusHistoryRow { Id = Guid.NewGuid(), OrderId = pre.Id, FromStatus = null, ToStatus = pre.Status, ChangedBy = by, Reason = "Split from the order: waiting for stock" });
            await db.SaveChangesAsync(ct);
        }

        // the holds shrink to what will be sent; a product left at zero is given back
        foreach (var (productId, qty) in accepted)
        {
            if (qty <= 0) await db.Database.ExecuteSqlAsync($"UPDATE stock_reservation SET status = 'released', closed_at = now() WHERE order_id = {orderId} AND product_id = {productId} AND status = 'active'", ct);
            else await db.Database.ExecuteSqlAsync($"UPDATE stock_reservation SET units = {qty} WHERE order_id = {orderId} AND product_id = {productId} AND status = 'active' AND units > {qty}", ct);
        }
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<DispatchResult> DispatchAsync(Guid orderId, Guid repId, Guid? by, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var rows = await db.Database.SqlQuery<string>($"""SELECT status AS "Value" FROM customer_order WHERE id = {orderId} FOR UPDATE""").ToListAsync(ct);
        if (rows.Count == 0) return new DispatchResult(DispatchOutcome.WrongStatus, []);
        var status = rows[0];
        var current = await db.Database.SqlQuery<Guid>($"""SELECT assigned_to AS "Value" FROM delivery_assignment WHERE order_id = {orderId} AND status <> 'cancelled'""").ToListAsync(ct);
        if (status is OrderStatus.OnTheWay or OrderStatus.Delivered)
            return new DispatchResult(current.Count > 0 && current[0] == repId ? DispatchOutcome.AlreadyDispatched : current.Count > 0 ? DispatchOutcome.WrongRep : DispatchOutcome.WrongStatus, []);
        if (status != OrderStatus.Preparing) return new DispatchResult(DispatchOutcome.WrongStatus, []);
        var rep = await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM app_user WHERE id = {repId}""").SingleAsync(ct);
        if (rep == 0) return new DispatchResult(DispatchOutcome.RepNotFound, []);

        // what must leave the warehouse: every accepted unit
        var needed = await db.Database.SqlQuery<NeedRow>($"""
            SELECT product_id AS "ProductId", coalesce(qty_accepted, qty_requested) AS "Qty" FROM order_line WHERE order_id = {orderId} AND coalesce(qty_accepted, qty_requested) > 0
            """).ToListAsync(ct);
        var issue = await inventory.IssueAsync(orderId, by, ct);
        var short_ = new List<ReservationLine>(issue.Short);
        foreach (var n in needed)
        {
            var got = issue.Issued.Where(i => i.ProductId == n.ProductId).Sum(i => i.Qty);
            if (got < n.Qty && short_.All(s => s.ProductId != n.ProductId)) short_.Add(new ReservationLine(n.ProductId, n.Qty - got));
        }
        if (short_.Count > 0) { await tx.RollbackAsync(ct); return new DispatchResult(DispatchOutcome.NotEnoughStock, short_); }

        await db.Database.ExecuteSqlAsync($"UPDATE customer_order SET status = 'ontheway' WHERE id = {orderId}", ct);
        await db.Database.ExecuteSqlAsync($"INSERT INTO order_status_history (order_id, from_status, to_status, changed_by, reason) VALUES ({orderId}, 'preparing', 'ontheway', {by}, NULL)", ct);
        await db.Database.ExecuteSqlAsync($"INSERT INTO delivery_assignment (order_id, assigned_to, assigned_by) VALUES ({orderId}, {repId}, {by})", ct);
        await tx.CommitAsync(ct);
        return new DispatchResult(DispatchOutcome.Dispatched, []);
    }

    private sealed class NeedRow { public Guid ProductId { get; set; } public int Qty { get; set; } }
}
