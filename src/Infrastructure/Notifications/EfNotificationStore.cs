using AxilRep.Application.Notifications;
using AxilRep.Domain.Notifications;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AxilRep.Infrastructure.Notifications;

public sealed class EfNotificationStore(AxilDbContext db) : INotificationStore
{
    public async Task AddAsync(Notification notification, CancellationToken ct = default)
    {
        db.Notifications.Add(notification);
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<Notification>> ListForUserAsync(Guid userId, bool unreadOnly, int take, CancellationToken ct = default)
    {
        var q = db.Notifications.AsNoTracking().Where(n => n.UserId == userId);
        if (unreadOnly) q = q.Where(n => n.ReadAt == null);
        return await q.OrderByDescending(n => n.CreatedAt).Take(Math.Clamp(take, 1, 200)).ToListAsync(ct);
    }

    public Task<int> CountUnreadAsync(Guid userId, CancellationToken ct = default) =>
        db.Notifications.CountAsync(n => n.UserId == userId && n.ReadAt == null, ct);

    public async Task<bool> MarkReadAsync(Guid userId, Guid id, DateTimeOffset at, CancellationToken ct = default)
    {
        var exists = await db.Notifications.AnyAsync(n => n.Id == id && n.UserId == userId, ct);
        if (!exists) return false;
        await db.Notifications.Where(n => n.Id == id && n.UserId == userId && n.ReadAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.ReadAt, at), ct);
        return true;
    }

    public Task<int> MarkAllReadAsync(Guid userId, DateTimeOffset at, CancellationToken ct = default) =>
        db.Notifications.Where(n => n.UserId == userId && n.ReadAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.ReadAt, at), ct);

    public async Task UpsertDeviceTokenAsync(Guid userId, string platform, string token, DateTimeOffset at, CancellationToken ct = default)
    {
        var existing = await db.DeviceTokens.FirstOrDefaultAsync(d => d.Token == token, ct);
        if (existing is null)
            db.DeviceTokens.Add(new DeviceToken { UserId = userId, Platform = platform, Token = token, LastSeenAt = at, CreatedAt = at });
        else
        {
            existing.UserId = userId;
            existing.Platform = platform;
            existing.LastSeenAt = at;
        }
        await db.SaveChangesAsync(ct);
    }

    public async Task<bool> RemoveDeviceTokenAsync(Guid userId, string token, CancellationToken ct = default) =>
        await db.DeviceTokens.Where(d => d.UserId == userId && d.Token == token).ExecuteDeleteAsync(ct) > 0;

    public async Task<IReadOnlyList<DeviceToken>> ListDeviceTokensAsync(Guid userId, CancellationToken ct = default) =>
        await db.DeviceTokens.AsNoTracking().Where(d => d.UserId == userId).ToListAsync(ct);
}
