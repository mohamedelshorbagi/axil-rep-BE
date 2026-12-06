using AxilRep.Application.Orders;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Infrastructure.Orders;

public sealed class EfSpecialDiscountStore(AxilDbContext db, TimeProvider clock) : ISpecialDiscountStore
{
    public async Task<SpecialDiscountRequest?> GetAsync(Guid orderId, CancellationToken ct = default)
    {
        var r = await (from q in db.SpecialDiscountRequests.AsNoTracking()
                       join o in db.Orders.AsNoTracking() on q.OrderId equals o.Id
                       where q.OrderId == orderId
                       select new { q, o.SpecialDiscountAmount }).FirstOrDefaultAsync(ct);
        return r is null ? null : new SpecialDiscountRequest(r.q.Id, r.q.OrderId, r.q.Status, r.q.Note, r.q.CreatedAt, r.q.DecisionKind, r.q.DecisionValue,
            r.q.Status == SpecialDiscountStatus.Approved ? r.SpecialDiscountAmount : null, r.q.RejectReason, r.q.DecidedAt);
    }

    public async Task<(IReadOnlyList<SpecialDiscountQueueItem> Items, int Total)> ListAsync(string? status, IReadOnlyList<Guid>? areas, int skip, int take, CancellationToken ct = default)
    {
        var all = areas is null;
        var list = (areas ?? []).ToList();
        var query = from q in db.SpecialDiscountRequests.AsNoTracking()
                    join o in db.Orders.AsNoTracking() on q.OrderId equals o.Id
                    join p in db.Pharmacies.AsNoTracking() on o.PharmacyId equals p.Id
                    where (all || (p.AreaId != null && list.Contains(p.AreaId.Value)))
                          && (status == null || q.Status == status)
                          // a waiting request whose order was cancelled or rejected meanwhile has nothing left to decide
                          && (q.Status != SpecialDiscountStatus.Pending || o.Status == OrderStatus.Awaiting)
                    select new { q, o, p };
        var total = await query.CountAsync(ct);
        var items = await query.OrderBy(x => x.q.Status == SpecialDiscountStatus.Pending ? 0 : 1).ThenBy(x => x.q.CreatedAt).Skip(skip).Take(take)
            .Select(x => new SpecialDiscountQueueItem(x.o.Id, x.o.OrderNo, x.o.Status, x.q.Status, x.p.Name, x.p.AreaId, x.o.NetTotal, x.q.Note, x.q.CreatedAt))
            .ToListAsync(ct);
        return (items, total);
    }

    public async Task<AskOutcome> CreateAsync(Guid orderId, Guid requestedBy, string? note, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // the status check is part of the update: only one of two simultaneous callers moves the order
        var moved = await db.Orders.Where(o => o.Id == orderId && o.Status == OrderStatus.Requested)
            .ExecuteUpdateAsync(u => u.SetProperty(o => o.Status, OrderStatus.Awaiting), ct);
        if (moved == 0) return AskOutcome.OrderMoved;
        db.SpecialDiscountRequests.Add(new SpecialDiscountRequestRow { Id = Guid.NewGuid(), OrderId = orderId, RequestedBy = requestedBy, Note = note });
        db.OrderStatusHistory.Add(new OrderStatusHistoryRow
            { Id = Guid.NewGuid(), OrderId = orderId, FromStatus = OrderStatus.Requested, ToStatus = OrderStatus.Awaiting, ChangedBy = requestedBy, Reason = "Special discount requested" });
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            db.ChangeTracker.Clear();
            return AskOutcome.AlreadyAsked;   // the transaction rolls back, so the order stays requested
        }
        await tx.CommitAsync(ct);
        return AskOutcome.Created;
    }

    public async Task<bool> DecideAsync(SpecialDiscountDecision d, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var now = clock.GetUtcNow();
        var decided = await db.SpecialDiscountRequests.Where(q => q.OrderId == d.OrderId && q.Status == SpecialDiscountStatus.Pending)
            .ExecuteUpdateAsync(u => u
                .SetProperty(q => q.Status, d.Approved ? SpecialDiscountStatus.Approved : SpecialDiscountStatus.Rejected)
                .SetProperty(q => q.DecidedBy, d.DecidedBy).SetProperty(q => q.DecidedAt, now)
                .SetProperty(q => q.DecisionKind, d.Kind).SetProperty(q => q.DecisionValue, d.Value).SetProperty(q => q.RejectReason, d.RejectReason), ct);
        if (decided == 0) return false;
        var moved = await db.Orders.Where(o => o.Id == d.OrderId && o.Status == OrderStatus.Awaiting)
            .ExecuteUpdateAsync(u => u
                .SetProperty(o => o.Status, OrderStatus.Requested)
                .SetProperty(o => o.SpecialDiscountKind, d.Approved ? d.Kind : null)
                .SetProperty(o => o.SpecialDiscountValue, d.Approved ? d.Value : null)
                .SetProperty(o => o.SpecialDiscountAmount, d.Amount)
                .SetProperty(o => o.SpecialDiscountBy, d.Approved ? d.DecidedBy : null)
                .SetProperty(o => o.SpecialDiscountAt, d.Approved ? now : null)
                .SetProperty(o => o.NetTotal, d.NewNet), ct);
        if (moved == 0) return false;   // the order was cancelled meanwhile: nothing is saved
        db.OrderStatusHistory.Add(new OrderStatusHistoryRow
        {
            Id = Guid.NewGuid(), OrderId = d.OrderId, FromStatus = OrderStatus.Awaiting, ToStatus = OrderStatus.Requested, ChangedBy = d.DecidedBy,
            Reason = d.Approved ? "Special discount approved" : $"Special discount rejected: {d.RejectReason}"
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }
}
