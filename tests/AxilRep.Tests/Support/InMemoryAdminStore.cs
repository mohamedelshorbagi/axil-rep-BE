using AxilRep.Application.Admin;
using AxilRep.Application.Auth;

namespace AxilRep.Tests.Support;

/// <summary>In-memory IAdminStore that mirrors the SQL rules and keeps the fake auth store in step with user changes.</summary>
public sealed class InMemoryAdminStore(FakeAuthStore auth) : IAdminStore, IAuditWriter
{
    public List<UserSummary> Users { get; } = [];
    public List<AuditRecord> Audits { get; } = [];
    public List<RoleInfo> Roles { get; } =
    [
        new(Guid.NewGuid(), "admin", "Admin", "مدير", "admin", ["users.manage", "roles.manage"]),
        new(Guid.NewGuid(), "sales_rep", "Sales rep", "مندوب", "sales", []),
        new(Guid.NewGuid(), "medical_rep", "Medical rep", "مندوب طبي", "medical", [])
    ];
    public List<PermissionInfo> Permissions { get; } =
        [new("users.manage", "Manage users"), new("roles.manage", "Manage roles"), new("audit.view", "View audit log"), new("orders.place", "Place orders")];

    public Task<UserPage> ListUsersAsync(string? search, bool? active, int skip, int take, CancellationToken ct = default)
    {
        var q = Users.AsEnumerable();
        if (!string.IsNullOrWhiteSpace(search))
            q = q.Where(u => u.FullName.Contains(search, StringComparison.OrdinalIgnoreCase)
                             || (u.Email?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false) || (u.Phone?.Contains(search) ?? false));
        if (active is { } a) q = q.Where(u => u.IsActive == a);
        var all = q.OrderBy(u => u.FullName).ToList();
        return Task.FromResult(new UserPage(all.Skip(skip).Take(take).ToList(), all.Count));
    }

    public Task<UserSummary?> GetUserAsync(Guid id, CancellationToken ct = default) => Task.FromResult(Users.FirstOrDefault(u => u.Id == id));
    public Task<bool> EmailTakenAsync(string email, Guid? except, CancellationToken ct = default) =>
        Task.FromResult(Users.Any(u => u.Id != except && string.Equals(u.Email, email, StringComparison.OrdinalIgnoreCase)));
    public Task<bool> PhoneTakenAsync(string phone, Guid? except, CancellationToken ct = default) =>
        Task.FromResult(Users.Any(u => u.Id != except && u.Phone == phone));
    public Task<Guid?> GetManagerIdAsync(Guid userId, CancellationToken ct = default) => Task.FromResult(Users.FirstOrDefault(u => u.Id == userId)?.ManagerId);
    public Task<IReadOnlyList<HierarchyMember>> ListByRolesAsync(IReadOnlyList<string> roleCodes, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<HierarchyMember>>(Users.Where(u => u.Roles.Any(roleCodes.Contains)).OrderBy(u => u.FullName)
            .Select(u => new HierarchyMember(u.Id, u.FullName, u.IsActive, u.Roles, u.ManagerId)).ToList());
    public Task<IReadOnlyList<RoleInfo>> ListRolesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<RoleInfo>>(Roles.ToList());
    public Task<IReadOnlyList<PermissionInfo>> ListPermissionsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<PermissionInfo>>(Permissions.ToList());

    public Task<Guid> CreateUserAsync(CreateUserRequest r, string normalizedPhone, IReadOnlyList<string> roleCodes, AuditRecord audit, CancellationToken ct = default)
    {
        var id = Guid.NewGuid();
        var phone = string.IsNullOrEmpty(normalizedPhone) ? null : normalizedPhone;
        Users.Add(new UserSummary(id, r.FullName, r.Email, phone, r.Locale ?? "en", true, true, r.ManagerId, null, roleCodes.ToList(), (r.Scopes ?? []).ToList()));
        auth.Users.Add(new UserAccount(id, r.FullName, r.Email, phone, null, true, true, r.Locale ?? "en", roleCodes, [], []));
        Audits.Add(audit with { EntityId = id.ToString() });
        return Task.FromResult(id);
    }

    private void Replace(Guid id, Func<UserSummary, UserSummary> f) => Users[Users.FindIndex(u => u.Id == id)] = f(Users.First(u => u.Id == id));

    public Task UpdateUserAsync(Guid id, UpdateUserRequest r, string? phone, AuditRecord audit, CancellationToken ct = default)
    {
        Replace(id, u => u with { FullName = r.FullName, Email = r.Email, Phone = phone, Locale = r.Locale ?? u.Locale, ManagerId = r.ManagerId });
        Audits.Add(audit);
        return Task.CompletedTask;
    }

    public Task SetUserRolesAsync(Guid id, IReadOnlyList<string> roleCodes, AuditRecord audit, CancellationToken ct = default)
    {
        Replace(id, u => u with { Roles = roleCodes.OrderBy(c => c).ToList() });
        Audits.Add(audit);
        return Task.CompletedTask;
    }

    public Task SetUserScopesAsync(Guid id, IReadOnlyList<ScopeInput> scopes, AuditRecord audit, CancellationToken ct = default)
    {
        Replace(id, u => u with { Scopes = scopes.ToList() });
        Audits.Add(audit);
        return Task.CompletedTask;
    }

    public Task SetActiveAsync(Guid id, bool active, AuditRecord audit, CancellationToken ct = default)
    {
        Replace(id, u => u with { IsActive = active });
        var i = auth.Users.FindIndex(u => u.Id == id);
        if (i >= 0) auth.Users[i] = auth.Users[i] with { IsActive = active };
        if (!active) foreach (var s in auth.Sessions.Where(s => s.UserId == id && s.RevokedAt is null)) s.RevokedAt = DateTimeOffset.UtcNow;
        Audits.Add(audit);
        return Task.CompletedTask;
    }

    public Task SetRolePermissionsAsync(Guid roleId, IReadOnlyList<string> permissionCodes, AuditRecord audit, CancellationToken ct = default)
    {
        Roles[Roles.FindIndex(r => r.Id == roleId)] = Roles.First(r => r.Id == roleId) with { Permissions = permissionCodes.OrderBy(c => c).ToList() };
        Audits.Add(audit);
        return Task.CompletedTask;
    }

    public Task<AuditPage> QueryAuditAsync(AuditQuery q, CancellationToken ct = default)
    {
        var rows = Audits.Where(a => (q.EntityType is null || a.EntityType == q.EntityType) && (q.Action is null || a.Action == q.Action)
                                     && (q.ActorUserId is null || a.ActorUserId == q.ActorUserId)).ToList();
        var items = rows.Skip(q.Skip).Take(q.Take)
            .Select((a, i) => new AuditEntry(i + 1, DateTimeOffset.UtcNow, a.ActorUserId, null, a.Action, a.EntityType, a.EntityId, a.BeforeJson, a.AfterJson, a.Ip)).ToList();
        return Task.FromResult(new AuditPage(items, rows.Count));
    }

    public Task WriteAsync(AuditRecord record, CancellationToken ct = default)
    {
        Audits.Add(record);
        return Task.CompletedTask;
    }
}
