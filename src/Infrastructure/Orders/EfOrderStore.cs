using AxilRep.Application.Catalog;
using AxilRep.Infrastructure.Admin;
using AxilRep.Application.Orders;
using AxilRep.Infrastructure.Catalog;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Infrastructure.Orders;

public sealed class EfOrderStore(AxilDbContext db) : IOrderStore
{
    public async Task<PharmacyRef?> GetPharmacyAsync(Guid id, CancellationToken ct = default) =>
        await db.Pharmacies.AsNoTracking().Where(p => p.Id == id).Select(p => new PharmacyRef(p.Id, p.Name, p.AreaId, p.Active, p.AppUserId)).FirstOrDefaultAsync(ct);

    public async Task<PharmacyRef?> GetPharmacyForUserAsync(Guid userId, CancellationToken ct = default) =>
        await db.Pharmacies.AsNoTracking().Where(p => p.AppUserId == userId).Select(p => new PharmacyRef(p.Id, p.Name, p.AreaId, p.Active, p.AppUserId)).FirstOrDefaultAsync(ct);

    public async Task<IReadOnlyList<Product>> GetProductsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default) =>
        (await db.Products.AsNoTracking().Where(p => ids.Contains(p.Id)).ToListAsync(ct)).Select(EfProductStore.ToProduct).ToList();

    public async Task<bool> PlaceAsync(IReadOnlyList<NewOrder> orders, CancellationToken ct = default)
    {
        // The row classes have no navigation properties, so EF does not order inserts by foreign key: save each step on its own, inside one transaction.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            foreach (var o in orders)
            {
                db.Orders.Add(new CustomerOrderRow
                {
                    Id = o.Id, PharmacyId = o.PharmacyId, PlacedBy = o.PlacedBy, PlacedByRep = o.PlacedByRep, ParentOrderId = o.ParentOrderId,
                    Status = o.Status, PaymentMethod = o.PaymentMethod, Note = o.Note,
                    GrossTotal = o.Price.Gross, ProductDiscountTotal = o.Price.ProductDiscount, CashDiscountPct = o.Price.CashDiscountPct,
                    CashDiscountAmount = o.Price.CashDiscount, PointsUsed = o.Price.PointsUsed, PointsValue = o.Price.PointsValue, NetTotal = o.Price.Net
                });
                if (o.Audit is not null) db.AuditLog.Add(EfAdminStore.ToRow(o.Audit));
                await db.SaveChangesAsync(ct);
                // points the order spends leave the ledger in the same transaction; the database refuses a balance below zero
                if (o.Price.PointsUsed > 0)
                    await db.Database.ExecuteSqlAsync($"""
                        INSERT INTO points_ledger (pharmacy_id, type, points, ref_type, ref_id, user_id, note)
                        VALUES ({o.PharmacyId}, 'redeem', {-o.Price.PointsUsed}, 'order', {o.Id}, {o.PlacedBy}, 'Redeemed at checkout')
                        """, ct);
            }
            foreach (var o in orders)
            {
                foreach (var l in o.Price.Lines)
                    db.OrderLines.Add(new OrderLineRow
                    {
                        Id = Guid.NewGuid(), OrderId = o.Id, ProductId = l.ProductId, QtyRequested = l.Qty,
                        UnitPrice = l.UnitPrice, ProductDiscountPct = l.ProductDiscountPct, UnitNetPrice = l.UnitNetPrice
                    });
                db.OrderStatusHistory.Add(new OrderStatusHistoryRow
                {
                    Id = Guid.NewGuid(), OrderId = o.Id, FromStatus = null, ToStatus = o.Status, ChangedBy = o.PlacedBy,
                    Reason = o.ParentOrderId is null ? "Placed" : "Split from the order: waiting for stock"
                });
            }
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return true;
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "customer_order_pkey" })
        {
            db.ChangeTracker.Clear();
            return false;
        }
    }

    public async Task<(IReadOnlyList<OrderSummary> Items, int Total)> ListOrdersAsync(Guid pharmacyId, string? status, int skip, int take, CancellationToken ct = default)
    {
        var query = db.Orders.AsNoTracking().Where(o => o.PharmacyId == pharmacyId && (status == null || o.Status == status));
        var total = await query.CountAsync(ct);
        var items = await query.OrderByDescending(o => o.CreatedAt).ThenByDescending(o => o.OrderNo).Skip(skip).Take(take)
            .Select(o => new OrderSummary(o.Id, o.OrderNo, o.Status, o.PaymentMethod, o.NetTotal, o.CreatedAt, o.ParentOrderId, o.PlacedByRep,
                db.OrderLines.Count(l => l.OrderId == o.Id)))
            .ToListAsync(ct);
        return (items, total);
    }

    public async Task<IReadOnlyList<TimelineRow>> GetTimelineAsync(Guid orderId, CancellationToken ct = default) =>
        await db.OrderStatusHistory.AsNoTracking().Where(h => h.OrderId == orderId).OrderBy(h => h.CreatedAt).ThenBy(h => h.FromStatus == null ? 0 : 1)
            .Select(h => new TimelineRow(h.FromStatus, h.ToStatus, h.CreatedAt, h.ChangedBy, h.Reason)).ToListAsync(ct);

    public async Task<bool> TransitionAsync(Guid orderId, string from, string to, Guid? changedBy, string? reason, CancellationToken ct = default, bool fillAccepted = false)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // the status check is part of the update, so two people moving the same order cannot both win
        var moved = await db.Orders.Where(o => o.Id == orderId && o.Status == from)
            .ExecuteUpdateAsync(u => u
                .SetProperty(o => o.Status, to)
                .SetProperty(o => o.CancelReason, o => to == OrderStatus.Cancelled ? reason : o.CancelReason)
                .SetProperty(o => o.RejectReason, o => to == OrderStatus.Rejected ? reason : o.RejectReason), ct);
        if (moved == 0) return false;
        if (fillAccepted)
            await db.OrderLines.Where(l => l.OrderId == orderId && l.QtyAccepted == null).ExecuteUpdateAsync(u => u.SetProperty(l => l.QtyAccepted, l => l.QtyRequested), ct);
        db.OrderStatusHistory.Add(new OrderStatusHistoryRow { Id = Guid.NewGuid(), OrderId = orderId, FromStatus = from, ToStatus = to, ChangedBy = changedBy, Reason = reason });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<(IReadOnlyList<DeskOrderSummary> Items, int Total)> ListDeskAsync(DeskQuery q, CancellationToken ct = default)
    {
        var allAreas = q.Areas is null;
        var areas = (q.Areas ?? []).ToList();
        var query = from o in db.Orders.AsNoTracking()
                    join p in db.Pharmacies.AsNoTracking() on o.PharmacyId equals p.Id
                    where (allAreas || (p.AreaId != null && areas.Contains(p.AreaId.Value)))
                          && (q.Status == null || o.Status == q.Status)
                          && (q.PharmacyId == null || o.PharmacyId == q.PharmacyId)
                          && (q.AreaId == null || p.AreaId == q.AreaId)
                          && (q.OrderNo == null || o.OrderNo == q.OrderNo)
                    select new { o, p };
        var total = await query.CountAsync(ct);
        // the queue to work through is oldest first; every other view shows the newest first
        var queue = q.Status is OrderStatus.Requested or OrderStatus.Awaiting;
        var ordered = queue ? query.OrderBy(x => x.o.CreatedAt).ThenBy(x => x.o.OrderNo) : query.OrderByDescending(x => x.o.CreatedAt).ThenByDescending(x => x.o.OrderNo);
        var items = await ordered.Skip(q.Skip).Take(q.Take)
            .Select(x => new DeskOrderSummary(x.o.Id, x.o.OrderNo, x.o.Status, x.o.PaymentMethod, x.o.NetTotal, x.o.CreatedAt, x.o.ParentOrderId, x.o.PlacedByRep,
                db.OrderLines.Count(l => l.OrderId == x.o.Id), x.p.Id, x.p.Name, x.p.AreaId))
            .ToListAsync(ct);
        return (items, total);
    }

    public async Task<bool> SaveQuantitiesAsync(Guid orderId, string expectedStatus, IReadOnlyDictionary<Guid, int> accepted, OrderTotals t, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var saved = await db.Orders.Where(o => o.Id == orderId && o.Status == expectedStatus)
            .ExecuteUpdateAsync(u => u.SetProperty(o => o.GrossTotal, t.Gross).SetProperty(o => o.ProductDiscountTotal, t.ProductDiscount)
                .SetProperty(o => o.CashDiscountAmount, t.CashDiscount).SetProperty(o => o.NetTotal, t.Net), ct);
        if (saved == 0) return false;
        foreach (var (productId, qty) in accepted)
            await db.OrderLines.Where(l => l.OrderId == orderId && l.ProductId == productId).ExecuteUpdateAsync(u => u.SetProperty(l => l.QtyAccepted, qty), ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<string?> GetPharmacyPhoneAsync(Guid pharmacyId, CancellationToken ct = default) =>
        await db.Pharmacies.AsNoTracking().Where(p => p.Id == pharmacyId).Select(p => p.Phone).FirstOrDefaultAsync(ct);

    public async Task<(Guid? UserId, string Locale)?> GetPharmacyRecipientAsync(Guid pharmacyId, CancellationToken ct = default)
    {
        var r = await (from p in db.Pharmacies.AsNoTracking()
                       where p.Id == pharmacyId
                       join u in db.Users.AsNoTracking() on p.AppUserId equals u.Id into users
                       from u in users.DefaultIfEmpty()
                       select new { p.AppUserId, Locale = u != null ? u.Locale : "en" }).FirstOrDefaultAsync(ct);
        return r is null ? null : (r.AppUserId, r.Locale);
    }

    public async Task<Order?> GetOrderAsync(Guid id, CancellationToken ct = default) => (await LoadAsync(db.Orders.Where(o => o.Id == id), ct)).FirstOrDefault();

    public async Task<IReadOnlyList<Order>> GetChildOrdersAsync(Guid parentId, CancellationToken ct = default) =>
        await LoadAsync(db.Orders.Where(o => o.ParentOrderId == parentId), ct);

    private async Task<IReadOnlyList<Order>> LoadAsync(IQueryable<CustomerOrderRow> query, CancellationToken ct)
    {
        var rows = await query.AsNoTracking().OrderBy(o => o.OrderNo).ToListAsync(ct);
        var ids = rows.Select(o => o.Id).ToList();
        var lines = await (from l in db.OrderLines.AsNoTracking()
                           join p in db.Products.AsNoTracking() on l.ProductId equals p.Id
                           where ids.Contains(l.OrderId)
                           orderby p.Code
                           select new { l.OrderId, Line = new OrderLineView(p.Id, p.Code, p.NameEn, p.NameAr, l.QtyRequested, l.QtyAccepted, l.UnitPrice, l.ProductDiscountPct, l.UnitNetPrice) })
                          .ToListAsync(ct);
        return rows.Select(o => new Order(o.Id, o.OrderNo, o.PharmacyId, o.Status, o.PaymentMethod, o.Note, o.ParentOrderId, o.PlacedByRep,
            o.GrossTotal, o.ProductDiscountTotal, o.CashDiscountPct, o.CashDiscountAmount, o.SpecialDiscountAmount, o.PointsUsed, o.PointsValue, o.NetTotal,
            o.CreatedAt, lines.Where(l => l.OrderId == o.Id).Select(l => l.Line).ToList())).ToList();
    }

    // ---------- saved carts ----------

    public async Task<IReadOnlyList<SavedCart>> ListCartsAsync(Guid pharmacyId, CancellationToken ct = default)
    {
        var carts = await db.SavedCarts.AsNoTracking().Where(c => c.PharmacyId == pharmacyId).OrderBy(c => c.Name).ToListAsync(ct);
        return await WithLinesAsync(carts, ct);
    }

    public async Task<SavedCart?> GetCartAsync(Guid id, CancellationToken ct = default)
    {
        var carts = await db.SavedCarts.AsNoTracking().Where(c => c.Id == id).ToListAsync(ct);
        return (await WithLinesAsync(carts, ct)).FirstOrDefault();
    }

    private async Task<IReadOnlyList<SavedCart>> WithLinesAsync(List<SavedCartRow> carts, CancellationToken ct)
    {
        var ids = carts.Select(c => c.Id).ToList();
        var lines = await db.SavedCartLines.AsNoTracking().Where(l => ids.Contains(l.CartId)).ToListAsync(ct);
        return carts.Select(c => new SavedCart(c.Id, c.PharmacyId, c.Name,
            lines.Where(l => l.CartId == c.Id).OrderBy(l => l.Id).Select(l => new SavedCartLine(l.ProductId, l.Qty)).ToList(), c.UpdatedAt)).ToList();
    }

    public Task<bool> CartNameTakenAsync(Guid pharmacyId, string name, Guid? exceptId, CancellationToken ct = default)
    {
        var wanted = name.Trim().ToLower();
        return db.SavedCarts.AnyAsync(c => c.PharmacyId == pharmacyId && c.Name.Trim().ToLower() == wanted && c.Id != exceptId, ct);
    }

    public async Task<Guid> CreateCartAsync(Guid pharmacyId, string name, Guid? createdBy, IReadOnlyList<SavedCartLine> lines, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var id = Guid.NewGuid();
        db.SavedCarts.Add(new SavedCartRow { Id = id, PharmacyId = pharmacyId, Name = name, CreatedBy = createdBy, UpdatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync(ct);
        AddLines(id, lines);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return id;
    }

    public async Task UpdateCartAsync(Guid id, string name, IReadOnlyList<SavedCartLine> lines, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var cart = await db.SavedCarts.FirstAsync(c => c.Id == id, ct);
        cart.Name = name;
        cart.UpdatedAt = DateTimeOffset.UtcNow;
        db.SavedCartLines.RemoveRange(await db.SavedCartLines.Where(l => l.CartId == id).ToListAsync(ct));
        await db.SaveChangesAsync(ct);
        AddLines(id, lines);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task DeleteCartAsync(Guid id, CancellationToken ct = default)
    {
        // the lines go with the cart (ON DELETE CASCADE in the schema)
        await db.SavedCarts.Where(c => c.Id == id).ExecuteDeleteAsync(ct);
    }

    private void AddLines(Guid cartId, IReadOnlyList<SavedCartLine> lines)
    {
        foreach (var l in lines) db.SavedCartLines.Add(new SavedCartLineRow { Id = Guid.NewGuid(), CartId = cartId, ProductId = l.ProductId, Qty = l.Qty });
    }
}
