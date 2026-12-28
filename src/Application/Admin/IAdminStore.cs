namespace AxilRep.Application.Admin;

/// <summary>Persistence port for user, role and audit administration. Every change takes its audit record and writes both in one transaction.</summary>
public interface IAdminStore
{
    Task<UserPage> ListUsersAsync(string? search, bool? active, int skip, int take, CancellationToken ct = default);
    Task<UserSummary?> GetUserAsync(Guid id, CancellationToken ct = default);
    Task<bool> EmailTakenAsync(string email, Guid? exceptUserId, CancellationToken ct = default);
    Task<bool> PhoneTakenAsync(string phone, Guid? exceptUserId, CancellationToken ct = default);
    Task<Guid?> GetManagerIdAsync(Guid userId, CancellationToken ct = default);
    /// <summary>Every user holding at least one of the roles, active or not, ordered by name.</summary>
    Task<IReadOnlyList<HierarchyMember>> ListByRolesAsync(IReadOnlyList<string> roleCodes, CancellationToken ct = default);

    Task<IReadOnlyList<RoleInfo>> ListRolesAsync(CancellationToken ct = default);
    Task<IReadOnlyList<PermissionInfo>> ListPermissionsAsync(CancellationToken ct = default);

    Task<Guid> CreateUserAsync(CreateUserRequest request, string normalizedPhone, IReadOnlyList<string> roleCodes, AuditRecord audit, CancellationToken ct = default);
    Task UpdateUserAsync(Guid id, UpdateUserRequest request, string? normalizedPhone, AuditRecord audit, CancellationToken ct = default);
    Task SetUserRolesAsync(Guid id, IReadOnlyList<string> roleCodes, AuditRecord audit, CancellationToken ct = default);
    Task SetUserScopesAsync(Guid id, IReadOnlyList<ScopeInput> scopes, AuditRecord audit, CancellationToken ct = default);
    /// <summary>Deactivation also revokes every refresh session of the user.</summary>
    Task SetActiveAsync(Guid id, bool active, AuditRecord audit, CancellationToken ct = default);
    Task SetRolePermissionsAsync(Guid roleId, IReadOnlyList<string> permissionCodes, AuditRecord audit, CancellationToken ct = default);

    Task<AuditPage> QueryAuditAsync(AuditQuery query, CancellationToken ct = default);
}

public interface IAuditWriter
{
    Task WriteAsync(AuditRecord record, CancellationToken ct = default);
}
