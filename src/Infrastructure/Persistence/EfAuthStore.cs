using AxilRep.Application.Auth;
using AxilRep.Domain.Identity;
using Microsoft.EntityFrameworkCore;

namespace AxilRep.Infrastructure.Persistence;

public sealed class EfAuthStore(AxilDbContext db) : IAuthStore
{
    public async Task<UserAccount?> FindUserAsync(string identifier, CancellationToken ct = default)
    {
        UserRow? row;
        if (identifier.Contains('@'))
        {
            var email = identifier.ToLowerInvariant();
            row = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Email != null && u.Email.ToLower() == email, ct);
        }
        else
        {
            var phone = NormalizePhone(identifier);
            row = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Phone == phone, ct);
        }

        return row is null ? null : await LoadAccountAsync(row, ct);
    }

    public async Task<UserAccount?> GetUserAsync(Guid id, CancellationToken ct = default)
    {
        var row = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id, ct);
        return row is null ? null : await LoadAccountAsync(row, ct);
    }

    public async Task SetLastLoginAsync(Guid userId, DateTimeOffset at, CancellationToken ct = default) =>
        await db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(s => s.SetProperty(u => u.LastLoginAt, at), ct);

    public async Task AddRefreshSessionAsync(RefreshSession session, CancellationToken ct = default)
    {
        db.RefreshSessions.Add(session);
        await db.SaveChangesAsync(ct);
    }

    public Task<RefreshSession?> FindRefreshSessionAsync(string tokenHash, CancellationToken ct = default) =>
        db.RefreshSessions.FirstOrDefaultAsync(s => s.TokenHash == tokenHash, ct);

    public async Task RotateRefreshSessionAsync(RefreshSession old, RefreshSession next, DateTimeOffset at, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // The new row goes in first because replaced_by references it.
        db.RefreshSessions.Add(next);
        await db.SaveChangesAsync(ct);
        // The conditional update makes concurrent use of the same refresh token succeed only once;
        // when it loses the race the transaction rolls back and the new row disappears with it.
        var changed = await db.RefreshSessions
            .Where(s => s.Id == old.Id && s.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, at).SetProperty(x => x.ReplacedBy, next.Id), ct);
        if (changed != 1)
            throw new InvalidOperationException("Refresh token was already used.");
        await tx.CommitAsync(ct);
    }

    public async Task RevokeFamilyAsync(Guid familyId, DateTimeOffset at, CancellationToken ct = default) =>
        await db.RefreshSessions.Where(s => s.FamilyId == familyId && s.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, at), ct);

    public async Task AddPasswordTokenAsync(PasswordToken token, CancellationToken ct = default)
    {
        db.PasswordTokens.Add(token);
        await db.SaveChangesAsync(ct);
    }

    public Task<PasswordToken?> FindPasswordTokenAsync(string tokenHash, CancellationToken ct = default) =>
        db.PasswordTokens.AsNoTracking().FirstOrDefaultAsync(t => t.TokenHash == tokenHash, ct);

    public async Task CompletePasswordSetAsync(Guid userId, string passwordHash, PasswordToken token, DateTimeOffset at, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Single use: only the first request can flip used_at from null.
        var used = await db.PasswordTokens.Where(t => t.Id == token.Id && t.UsedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.UsedAt, at), ct);
        if (used != 1)
            throw new InvalidOperationException("Password token was already used.");
        await db.Users.Where(u => u.Id == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.PasswordHash, passwordHash).SetProperty(x => x.MustSetPassword, false), ct);
        await db.RefreshSessions.Where(s => s.UserId == userId && s.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, at), ct);
        await tx.CommitAsync(ct);
    }

    public static string NormalizePhone(string phone) => new(phone.Where(c => char.IsDigit(c) || c == '+').ToArray());

    private async Task<UserAccount> LoadAccountAsync(UserRow u, CancellationToken ct)
    {
        var roleIds = await db.UserRoles.Where(r => r.UserId == u.Id).Select(r => r.RoleId).ToListAsync(ct);
        var roles = await db.Roles.Where(r => roleIds.Contains(r.Id)).Select(r => r.Code).OrderBy(c => c).ToListAsync(ct);
        var permissions = await (from rp in db.RolePermissions
                                 join p in db.Permissions on rp.PermissionId equals p.Id
                                 where roleIds.Contains(rp.RoleId)
                                 select p.Code).Distinct().OrderBy(c => c).ToListAsync(ct);
        var scopes = (await db.UserScopes.Where(s => s.UserId == u.Id).Select(s => new { s.ScopeType, s.ScopeRef }).ToListAsync(ct))
            .Select(s => ScopeAccess.Format(s.ScopeType, s.ScopeRef)).OrderBy(s => s).ToList();
        return new UserAccount(u.Id, u.FullName, u.Email, u.Phone, u.PasswordHash, u.MustSetPassword, u.IsActive, u.Locale, roles, permissions, scopes);
    }
}
