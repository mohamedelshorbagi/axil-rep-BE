using AxilRep.Application.Sms;
using AxilRep.Domain.Sms;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AxilRep.Infrastructure.Sms;

/// <summary>PostgreSQL store for the separate sms_messages table.</summary>
public sealed class EfSmsMessageStore(AxilDbContext db) : ISmsMessageStore
{
    public async Task AddAsync(SmsMessage message, CancellationToken ct = default)
    {
        db.SmsMessages.Add(message);
        await db.SaveChangesAsync(ct);
    }

    public async Task UpdateAsync(SmsMessage message, CancellationToken ct = default)
    {
        if (db.Entry(message).State == EntityState.Detached) db.SmsMessages.Update(message);
        await db.SaveChangesAsync(ct);
    }

    public Task<SmsMessage?> GetAsync(Guid id, CancellationToken ct = default) =>
        db.SmsMessages.FirstOrDefaultAsync(m => m.Id == id, ct);

    public async Task<SmsPage> ListAsync(SmsQuery q, CancellationToken ct = default)
    {
        var query = db.SmsMessages.AsNoTracking().AsQueryable();
        if (q.Status is { } status) query = query.Where(m => m.Status == status);
        if (!string.IsNullOrWhiteSpace(q.EventType)) query = query.Where(m => m.EventType == q.EventType);
        if (!string.IsNullOrWhiteSpace(q.Phone)) query = query.Where(m => m.RecipientPhone == q.Phone);
        if (q.From is { } from) query = query.Where(m => m.CreatedAt >= from);
        if (q.To is { } to) query = query.Where(m => m.CreatedAt < to);
        var total = await query.CountAsync(ct);
        var items = await query.OrderByDescending(m => m.CreatedAt).Skip(Math.Max(0, q.Skip)).Take(Math.Clamp(q.Take, 1, 200)).ToListAsync(ct);
        return new SmsPage(items, total);
    }

    public async Task<IReadOnlyList<SmsMessage>> ListRetryableAsync(int maxAttempts, int take, CancellationToken ct = default) =>
        await db.SmsMessages.Where(m => m.Status == SmsStatus.Failed && m.Attempts < maxAttempts)
            .OrderBy(m => m.CreatedAt).Take(take).ToListAsync(ct);

    public async Task<IReadOnlyList<SmsCount>> CountAsync(DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct = default)
    {
        var query = db.SmsMessages.AsNoTracking().AsQueryable();
        if (from is { } f) query = query.Where(m => m.CreatedAt >= f);
        if (to is { } t) query = query.Where(m => m.CreatedAt < t);
        var rows = await query.GroupBy(m => new { m.EventType, m.Status })
            .Select(g => new { g.Key.EventType, g.Key.Status, Count = g.Count() }).ToListAsync(ct);
        return rows.Select(r => new SmsCount(r.EventType, r.Status, r.Count)).ToList();
    }
}
