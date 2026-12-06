using AxilRep.Application.Catalog;
using AxilRep.Application.Orders;
using AxilRep.Infrastructure.Catalog;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Infrastructure.Orders;

public sealed class EfOrderStore(AxilDbContext db) : IOrderStore
{
    public async Task<PharmacyRef?> GetPharmacyAsync(Guid id, CancellationToken ct = default) =>
        await db.Pharmacies.AsNoTracking().Where(p => p.Id == id).Select(p => new PharmacyRef(p.Id, p.Name, p.AreaId, p.Active)).FirstOrDefaultAsync(ct);

    public async Task<PharmacyRef?> GetPharmacyForUserAsync(Guid userId, CancellationToken ct = default) =>
        await db.Pharmacies.AsNoTracking().Where(p => p.AppUserId == userId).Select(p => new PharmacyRef(p.Id, p.Name, p.AreaId, p.Active)).FirstOrDefaultAsync(ct);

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
                await db.SaveChangesAsync(ct);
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
