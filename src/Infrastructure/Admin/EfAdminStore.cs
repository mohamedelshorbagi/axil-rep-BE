using AxilRep.Application.Admin;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AxilRep.Infrastructure.Admin;

/// <summary>Every mutating method saves the change and its audit row in one SaveChanges, so both happen or neither does.</summary>
public sealed class EfAdminStore(AxilDbContext db, TimeProvider clock) : IAdminStore, IAuditWriter
{
    public static AuditLogRow ToRow(AuditRecord a) => new()
    {
        OccurredAt = DateTimeOffset.UtcNow,
        ActorUserId = a.ActorUserId, Action = a.Action, EntityType = a.EntityType, EntityId = a.EntityId,
        BeforeData = a.BeforeJson, AfterData = a.AfterJson, IpAddress = a.Ip, CorrelationId = a.CorrelationId, OnBehalfOfUserId = a.OnBehalfOfUserId
    };

    public async Task WriteAsync(AuditRecord record, CancellationToken ct = default)
    {
        db.AuditLog.Add(ToRow(record));
        await db.SaveChangesAsync(ct);
    }

    // ---- reads ------------------------------------------------------------------------------------------------

    public async Task<UserPage> ListUsersAsync(string? search, bool? active, int skip, int take, CancellationToken ct = default)
    {
        var q = db.Users.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(search))
        {
            var like = $"%{search.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_")}%";
            q = q.Where(u => EF.Functions.ILike(u.FullName, like) || (u.Email != null && EF.Functions.ILike(u.Email, like)) || (u.Phone != null && u.Phone.Contains(search)));
        }
        if (active is { } a) q = q.Where(u => u.IsActive == a);
        var total = await q.CountAsync(ct);
        var rows = await q.OrderBy(u => u.FullName).ThenBy(u => u.Id).Skip(skip).Take(take).ToListAsync(ct);
        return new UserPage(await Summaries(rows, ct), total);
    }

    public async Task<UserSummary?> GetUserAsync(Guid id, CancellationToken ct = default)
    {
        var row = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id, ct);
        return row is null ? null : (await Summaries([row], ct))[0];
    }

    private async Task<List<UserSummary>> Summaries(List<UserRow> rows, CancellationToken ct)
    {
        var ids = rows.Select(r => r.Id).ToList();
        var roles = await (from ur in db.UserRoles.AsNoTracking() join r in db.Roles.AsNoTracking() on ur.RoleId equals r.Id
                           where ids.Contains(ur.UserId) select new { ur.UserId, r.Code }).ToListAsync(ct);
        var scopes = await db.UserScopes.AsNoTracking().Where(s => ids.Contains(s.UserId)).ToListAsync(ct);
        return rows.Select(u => new UserSummary(
            u.Id, u.FullName, u.Email, u.Phone, u.Locale, u.IsActive, u.MustSetPassword, u.ManagerId, u.LastLoginAt,
            roles.Where(r => r.UserId == u.Id).Select(r => r.Code).OrderBy(c => c).ToList(),
            scopes.Where(s => s.UserId == u.Id).OrderBy(s => s.ScopeType).ThenBy(s => s.ScopeRef).Select(s => new ScopeInput(s.ScopeType, s.ScopeRef)).ToList())).ToList();
    }

    public Task<bool> EmailTakenAsync(string email, Guid? exceptUserId, CancellationToken ct = default) =>
        db.Users.AnyAsync(u => u.Email != null && u.Email.ToLower() == email.ToLower() && u.Id != exceptUserId, ct);

    public Task<bool> PhoneTakenAsync(string phone, Guid? exceptUserId, CancellationToken ct = default) =>
        db.Users.AnyAsync(u => u.Phone == phone && u.Id != exceptUserId, ct);

    public async Task<Guid?> GetManagerIdAsync(Guid userId, CancellationToken ct = default) =>
        await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.ManagerId).FirstOrDefaultAsync(ct);

    public async Task<IReadOnlyList<HierarchyMember>> ListByRolesAsync(IReadOnlyList<string> roleCodes, CancellationToken ct = default)
    {
        var held = from ur in db.UserRoles.AsNoTracking() join r in db.Roles.AsNoTracking() on ur.RoleId equals r.Id
                   select new { ur.UserId, r.Code };
        var rows = await db.Users.AsNoTracking().Where(u => held.Any(h => h.UserId == u.Id && roleCodes.Contains(h.Code)))
            .OrderBy(u => u.FullName).ThenBy(u => u.Id).ToListAsync(ct);
        return (await Summaries(rows, ct)).Select(u => new HierarchyMember(u.Id, u.FullName, u.IsActive, u.Roles, u.ManagerId)).ToList();
    }

    public async Task<IReadOnlyList<RoleInfo>> ListRolesAsync(CancellationToken ct = default)
    {
        var roles = await db.Roles.AsNoTracking().OrderBy(r => r.Hierarchy).ThenBy(r => r.Code).ToListAsync(ct);
        var perms = await (from rp in db.RolePermissions.AsNoTracking() join p in db.Permissions.AsNoTracking() on rp.PermissionId equals p.Id
                           select new { rp.RoleId, p.Code }).ToListAsync(ct);
        return roles.Select(r => new RoleInfo(r.Id, r.Code, r.NameEn, r.NameAr, r.Hierarchy,
            perms.Where(p => p.RoleId == r.Id).Select(p => p.Code).OrderBy(c => c).ToList())).ToList();
    }

    public async Task<IReadOnlyList<PermissionInfo>> ListPermissionsAsync(CancellationToken ct = default) =>
        (await db.Permissions.AsNoTracking().OrderBy(p => p.Code).ToListAsync(ct)).Select(p => new PermissionInfo(p.Code, p.Description)).ToList();

    // ---- writes -----------------------------------------------------------------------------------------------

    public async Task<Guid> CreateUserAsync(CreateUserRequest r, string normalizedPhone, IReadOnlyList<string> roleCodes, AuditRecord audit, CancellationToken ct = default)
    {
        var id = Guid.NewGuid();
        db.Users.Add(new UserRow
        {
            Id = id, FullName = r.FullName, Email = r.Email, Phone = string.IsNullOrEmpty(normalizedPhone) ? null : normalizedPhone,
            MustSetPassword = true, IsActive = true, Locale = r.Locale ?? "en", ManagerId = r.ManagerId
        });
        await AddRolesAsync(id, roleCodes, ct);
        foreach (var s in r.Scopes ?? []) db.UserScopes.Add(new UserScopeRow { Id = Guid.NewGuid(), UserId = id, ScopeType = s.Type, ScopeRef = s.Ref });
        db.AuditLog.Add(ToRow(audit with { EntityId = id.ToString() }));
        await db.SaveChangesAsync(ct);
        return id;
    }

    public async Task UpdateUserAsync(Guid id, UpdateUserRequest r, string? normalizedPhone, AuditRecord audit, CancellationToken ct = default)
    {
        var u = await db.Users.FirstAsync(x => x.Id == id, ct);
        u.FullName = r.FullName; u.Email = r.Email; u.Phone = normalizedPhone; u.Locale = r.Locale ?? u.Locale; u.ManagerId = r.ManagerId;
        db.AuditLog.Add(ToRow(audit));
        await db.SaveChangesAsync(ct);
    }

    public async Task SetUserRolesAsync(Guid id, IReadOnlyList<string> roleCodes, AuditRecord audit, CancellationToken ct = default)
    {
        db.UserRoles.RemoveRange(await db.UserRoles.Where(x => x.UserId == id).ToListAsync(ct));
        await AddRolesAsync(id, roleCodes, ct);
        db.AuditLog.Add(ToRow(audit));
        await db.SaveChangesAsync(ct);
    }

    private async Task AddRolesAsync(Guid userId, IReadOnlyList<string> roleCodes, CancellationToken ct)
    {
        var roleIds = await db.Roles.Where(r => roleCodes.Contains(r.Code)).Select(r => r.Id).ToListAsync(ct);
        foreach (var rid in roleIds) db.UserRoles.Add(new UserRoleRow { UserId = userId, RoleId = rid });
    }

    public async Task SetUserScopesAsync(Guid id, IReadOnlyList<ScopeInput> scopes, AuditRecord audit, CancellationToken ct = default)
    {
        db.UserScopes.RemoveRange(await db.UserScopes.Where(x => x.UserId == id).ToListAsync(ct));
        // flush the removal first: the unique global-scope index must not see old and new rows together
        await db.SaveChangesAsync(ct);
        foreach (var s in scopes) db.UserScopes.Add(new UserScopeRow { Id = Guid.NewGuid(), UserId = id, ScopeType = s.Type, ScopeRef = s.Ref });
        db.AuditLog.Add(ToRow(audit));
        await db.SaveChangesAsync(ct);
    }

    public async Task SetActiveAsync(Guid id, bool active, AuditRecord audit, CancellationToken ct = default)
    {
        var u = await db.Users.FirstAsync(x => x.Id == id, ct);
        u.IsActive = active;
        if (!active)
        {
            var now = clock.GetUtcNow();
            foreach (var s in await db.RefreshSessions.Where(s => s.UserId == id && s.RevokedAt == null).ToListAsync(ct)) s.RevokedAt = now;
        }
        db.AuditLog.Add(ToRow(audit));
        await db.SaveChangesAsync(ct);
    }

    public async Task SetRolePermissionsAsync(Guid roleId, IReadOnlyList<string> permissionCodes, AuditRecord audit, CancellationToken ct = default)
    {
        db.RolePermissions.RemoveRange(await db.RolePermissions.Where(x => x.RoleId == roleId).ToListAsync(ct));
        var ids = await db.Permissions.Where(p => permissionCodes.Contains(p.Code)).Select(p => p.Id).ToListAsync(ct);
        foreach (var pid in ids) db.RolePermissions.Add(new RolePermissionRow { RoleId = roleId, PermissionId = pid });
        db.AuditLog.Add(ToRow(audit));
        await db.SaveChangesAsync(ct);
    }

    public async Task<AuditPage> QueryAuditAsync(AuditQuery f, CancellationToken ct = default)
    {
        var q = db.AuditLog.AsNoTracking().AsQueryable();
        if (f.EntityType is not null) q = q.Where(a => a.EntityType == f.EntityType);
        if (f.EntityId is not null) q = q.Where(a => a.EntityId == f.EntityId);
        if (f.ActorUserId is { } actor) q = q.Where(a => a.ActorUserId == actor);
        if (f.Action is not null) q = q.Where(a => a.Action == f.Action);
        if (f.From is { } from) q = q.Where(a => a.OccurredAt >= from);
        if (f.To is { } to) q = q.Where(a => a.OccurredAt < to);
        var total = await q.CountAsync(ct);
        var rows = await q.OrderByDescending(a => a.OccurredAt).ThenByDescending(a => a.Id).Skip(f.Skip).Take(f.Take).ToListAsync(ct);
        var actorIds = rows.Where(r => r.ActorUserId != null).Select(r => r.ActorUserId!.Value).Distinct().ToList();
        var names = await db.Users.AsNoTracking().Where(u => actorIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.FullName, ct);
        return new AuditPage(rows.Select(a => new AuditEntry(a.Id, a.OccurredAt, a.ActorUserId,
            a.ActorUserId is { } id && names.TryGetValue(id, out var n) ? n : null,
            a.Action, a.EntityType, a.EntityId, a.BeforeData, a.AfterData, a.IpAddress, a.OnBehalfOfUserId)).ToList(), total);
    }
}
