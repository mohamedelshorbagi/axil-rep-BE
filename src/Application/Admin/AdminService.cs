using System.Text.Json;
using AxilRep.Application.Auth;
using AxilRep.Domain.Identity;

namespace AxilRep.Application.Admin;

/// <summary>Rules for user and role administration. Storage and audit writing sit behind <see cref="IAdminStore"/>.</summary>
public sealed class AdminService(IAdminStore store, AuthService auth, IAuthStore authStore)
{
    private static readonly string[] ScopeTypes = ["global", "business_unit", "area", "district", "territory", "warehouse", "pharmacy"];
    private static readonly string[] Locales = ["en", "ar"];

    public Task<UserPage> ListUsersAsync(string? search, bool? active, int skip, int take, CancellationToken ct = default) =>
        store.ListUsersAsync(search?.Trim(), active, Math.Max(0, skip), Math.Clamp(take, 1, 200), ct);

    public Task<UserSummary?> GetUserAsync(Guid id, CancellationToken ct = default) => store.GetUserAsync(id, ct);

    public async Task<AdminResult<CreateUserResult>> CreateUserAsync(CreateUserRequest r, Guid actor, string? ip, CancellationToken ct = default)
    {
        var email = string.IsNullOrWhiteSpace(r.Email) ? null : r.Email.Trim();
        var phone = NormalizePhone(r.Phone);
        var invalid = await ValidateUserFieldsAsync(null, r.FullName, email, phone, r.Locale, r.ManagerId, r.RoleCodes ?? [], ct);
        if (invalid is not null) return AdminResult<CreateUserResult>.Fail(invalid.Value.Error, invalid.Value.Message);

        var roleCodes = (r.RoleCodes ?? []).Distinct().ToList();
        var roleError = await ValidateRolesAsync(roleCodes, ct);
        if (roleError is not null) return AdminResult<CreateUserResult>.Fail(AdminError.Invalid, roleError);
        var scopeError = ValidateScopes(r.Scopes ?? []);
        if (scopeError is not null) return AdminResult<CreateUserResult>.Fail(AdminError.Invalid, scopeError);

        var request = r with { FullName = r.FullName.Trim(), Email = email, Phone = phone, Locale = r.Locale ?? "en", RoleCodes = roleCodes };
        var audit = new AuditRecord(actor, "user.create", "user", null, AfterJson: Json(new
        {
            request.FullName, request.Email, request.Phone, request.Locale, request.ManagerId, Roles = roleCodes, Scopes = r.Scopes ?? []
        }), Ip: ip);
        var id = await store.CreateUserAsync(request, phone ?? "", roleCodes, audit, ct);

        var account = await authStore.GetUserAsync(id, ct);
        var sent = account is not null && await auth.SendPasswordLinkAsync(account, PasswordPurpose.SetPassword, ct);
        return AdminResult<CreateUserResult>.Ok(new CreateUserResult((await store.GetUserAsync(id, ct))!, sent));
    }

    public async Task<AdminResult<UserSummary>> UpdateUserAsync(Guid id, UpdateUserRequest r, Guid actor, string? ip, CancellationToken ct = default)
    {
        var existing = await store.GetUserAsync(id, ct);
        if (existing is null) return AdminResult<UserSummary>.Fail(AdminError.NotFound, "User not found");
        var email = string.IsNullOrWhiteSpace(r.Email) ? null : r.Email.Trim();
        var phone = NormalizePhone(r.Phone);
        // the level rule applies when the manager changes, so older data does not block editing a name or phone
        var rolesToCheck = r.ManagerId != existing.ManagerId ? existing.Roles : null;
        var invalid = await ValidateUserFieldsAsync(id, r.FullName, email, phone, r.Locale, r.ManagerId, rolesToCheck, ct);
        if (invalid is not null) return AdminResult<UserSummary>.Fail(invalid.Value.Error, invalid.Value.Message);

        var request = r with { FullName = r.FullName.Trim(), Email = email, Phone = phone, Locale = r.Locale ?? existing.Locale };
        var audit = new AuditRecord(actor, "user.update", "user", id.ToString(),
            Json(new { existing.FullName, existing.Email, existing.Phone, existing.Locale, existing.ManagerId }),
            Json(new { request.FullName, request.Email, request.Phone, request.Locale, request.ManagerId }), ip);
        await store.UpdateUserAsync(id, request, phone, audit, ct);
        return AdminResult<UserSummary>.Ok((await store.GetUserAsync(id, ct))!);
    }

    public async Task<AdminResult<UserSummary>> SetRolesAsync(Guid id, IReadOnlyList<string> roleCodes, Guid actor, string? ip, CancellationToken ct = default)
    {
        var existing = await store.GetUserAsync(id, ct);
        if (existing is null) return AdminResult<UserSummary>.Fail(AdminError.NotFound, "User not found");
        var codes = roleCodes.Distinct().ToList();
        var error = await ValidateRolesAsync(codes, ct);
        if (error is not null) return AdminResult<UserSummary>.Fail(AdminError.Invalid, error);
        if (id == actor && !codes.Contains("admin") && existing.Roles.Contains("admin"))
            return AdminResult<UserSummary>.Fail(AdminError.Invalid, "You cannot remove your own admin role");

        await store.SetUserRolesAsync(id, codes, new AuditRecord(actor, "user.roles", "user", id.ToString(), Json(existing.Roles), Json(codes), ip), ct);
        return AdminResult<UserSummary>.Ok((await store.GetUserAsync(id, ct))!);
    }

    public async Task<AdminResult<UserSummary>> SetScopesAsync(Guid id, IReadOnlyList<ScopeInput> scopes, Guid actor, string? ip, CancellationToken ct = default)
    {
        var existing = await store.GetUserAsync(id, ct);
        if (existing is null) return AdminResult<UserSummary>.Fail(AdminError.NotFound, "User not found");
        var error = ValidateScopes(scopes);
        if (error is not null) return AdminResult<UserSummary>.Fail(AdminError.Invalid, error);

        await store.SetUserScopesAsync(id, scopes, new AuditRecord(actor, "user.scopes", "user", id.ToString(), Json(existing.Scopes), Json(scopes), ip), ct);
        return AdminResult<UserSummary>.Ok((await store.GetUserAsync(id, ct))!);
    }

    public async Task<AdminResult<UserSummary>> SetActiveAsync(Guid id, bool active, Guid actor, string? ip, CancellationToken ct = default)
    {
        var existing = await store.GetUserAsync(id, ct);
        if (existing is null) return AdminResult<UserSummary>.Fail(AdminError.NotFound, "User not found");
        if (!active && id == actor) return AdminResult<UserSummary>.Fail(AdminError.Invalid, "You cannot deactivate your own account");
        if (existing.IsActive == active) return AdminResult<UserSummary>.Ok(existing);

        await store.SetActiveAsync(id, active,
            new AuditRecord(actor, active ? "user.activate" : "user.deactivate", "user", id.ToString(), Json(new { existing.IsActive }), Json(new { IsActive = active }), ip), ct);
        return AdminResult<UserSummary>.Ok((await store.GetUserAsync(id, ct))!);
    }

    /// <summary>Sends the set-password link again (SMS). False when the user has no phone or is inactive.</summary>
    public async Task<AdminResult<bool>> ResendPasswordLinkAsync(Guid id, Guid actor, string? ip, IAuditWriter audit, CancellationToken ct = default)
    {
        var account = await authStore.GetUserAsync(id, ct);
        if (account is null) return AdminResult<bool>.Fail(AdminError.NotFound, "User not found");
        var sent = await auth.SendPasswordLinkAsync(account, account.MustSetPassword ? PasswordPurpose.SetPassword : PasswordPurpose.ResetPassword, ct);
        if (!sent) return AdminResult<bool>.Fail(AdminError.Invalid, "The user is inactive or has no phone number for the SMS link");
        await audit.WriteAsync(new AuditRecord(actor, "user.password_link", "user", id.ToString(), Ip: ip), ct);
        return AdminResult<bool>.Ok(true);
    }

    public Task<IReadOnlyList<HierarchyMember>> ListHierarchyAsync(CancellationToken ct = default) =>
        store.ListByRolesAsync(HierarchyRules.Roles, ct);

    /// <summary>Changes only who the employee reports to. A null manager removes the link.</summary>
    public async Task<AdminResult<HierarchyMember>> SetManagerAsync(Guid id, Guid? managerId, Guid actor, string? ip, CancellationToken ct = default)
    {
        AdminResult<HierarchyMember> Invalid(string message) => AdminResult<HierarchyMember>.Fail(AdminError.Invalid, message);

        var user = await store.GetUserAsync(id, ct);
        if (user is null) return AdminResult<HierarchyMember>.Fail(AdminError.NotFound, "User not found");
        if (!HierarchyRules.HasManagerLevel(user.Roles)) return Invalid("This user has no place under a manager in the hierarchy");

        if (managerId is { } m)
        {
            if (m == id) return Invalid("A user cannot be their own manager");
            if (await store.GetUserAsync(m, ct) is not { } manager) return Invalid("Manager not found");
            if (!manager.IsActive) return Invalid("The manager is not active");
            if (HierarchyRules.Check(user.Roles, manager.Roles) is { } level) return Invalid(level);
            if (await LeadsBackAsync(id, m, ct)) return Invalid("This manager would create a reporting loop");
        }

        if (user.ManagerId != managerId)
            await store.UpdateUserAsync(id, new UpdateUserRequest(user.FullName, user.Email, user.Phone, user.Locale, managerId), user.Phone,
                new AuditRecord(actor, "user.manager", "user", id.ToString(), Json(new { user.ManagerId }), Json(new { ManagerId = managerId }), ip), ct);
        return AdminResult<HierarchyMember>.Ok(new HierarchyMember(user.Id, user.FullName, user.IsActive, user.Roles, managerId));
    }

    public Task<IReadOnlyList<RoleInfo>> ListRolesAsync(CancellationToken ct = default) => store.ListRolesAsync(ct);
    public Task<IReadOnlyList<PermissionInfo>> ListPermissionsAsync(CancellationToken ct = default) => store.ListPermissionsAsync(ct);

    public async Task<AdminResult<RoleInfo>> SetRolePermissionsAsync(Guid roleId, IReadOnlyList<string> permissionCodes, Guid actor, string? ip, CancellationToken ct = default)
    {
        var role = (await store.ListRolesAsync(ct)).FirstOrDefault(r => r.Id == roleId);
        if (role is null) return AdminResult<RoleInfo>.Fail(AdminError.NotFound, "Role not found");
        var codes = permissionCodes.Distinct().ToList();
        var known = (await store.ListPermissionsAsync(ct)).Select(p => p.Code).ToHashSet();
        var unknown = codes.Where(c => !known.Contains(c)).ToList();
        if (unknown.Count > 0) return AdminResult<RoleInfo>.Fail(AdminError.Invalid, $"Unknown permissions: {string.Join(", ", unknown)}");
        if (role.Code == "admin") return AdminResult<RoleInfo>.Fail(AdminError.Invalid, "The admin role always holds every permission");

        await store.SetRolePermissionsAsync(roleId, codes,
            new AuditRecord(actor, "role.permissions", "role", role.Code, Json(role.Permissions.OrderBy(x => x)), Json(codes.OrderBy(x => x)), ip), ct);
        return AdminResult<RoleInfo>.Ok((await store.ListRolesAsync(ct)).First(r => r.Id == roleId));
    }

    public Task<AuditPage> QueryAuditAsync(AuditQuery q, CancellationToken ct = default) =>
        store.QueryAuditAsync(q with { Skip = Math.Max(0, q.Skip), Take = Math.Clamp(q.Take, 1, 200) }, ct);

    // ---- validation -------------------------------------------------------------------------------------------

    private async Task<(AdminError Error, string Message)?> ValidateUserFieldsAsync(
        Guid? userId, string? fullName, string? email, string? phone, string? locale, Guid? managerId, IReadOnlyList<string>? roles, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(fullName)) return (AdminError.Invalid, "Full name is required");
        if (email is null && phone is null) return (AdminError.Invalid, "An e-mail or a phone number is required");
        if (email is not null && (!email.Contains('@') || email.Length > 254)) return (AdminError.Invalid, "E-mail is not valid");
        if (phone is not null && phone.Count(char.IsDigit) < 7) return (AdminError.Invalid, "Phone number is not valid");
        if (locale is not null && !Locales.Contains(locale)) return (AdminError.Invalid, "Locale must be en or ar");
        if (email is not null && await store.EmailTakenAsync(email, userId, ct)) return (AdminError.Conflict, "E-mail is already used");
        if (phone is not null && await store.PhoneTakenAsync(phone, userId, ct)) return (AdminError.Conflict, "Phone number is already used");

        if (managerId is { } m)
        {
            if (m == userId) return (AdminError.Invalid, "A user cannot be their own manager");
            if (await store.GetUserAsync(m, ct) is not { } manager) return (AdminError.Invalid, "Manager not found");
            if (await LeadsBackAsync(userId, m, ct)) return (AdminError.Invalid, "This manager would create a reporting loop");
            if (roles is not null && HierarchyRules.Check(roles, manager.Roles) is { } level) return (AdminError.Invalid, level);
        }
        return null;
    }

    /// <summary>True when the chain above the manager reaches the user (a cycle).</summary>
    private async Task<bool> LeadsBackAsync(Guid? userId, Guid managerId, CancellationToken ct)
    {
        var seen = new HashSet<Guid>();
        for (Guid? cursor = managerId; cursor is { } c && seen.Add(c); cursor = await store.GetManagerIdAsync(c, ct))
            if (c == userId) return true;
        return false;
    }

    private async Task<string?> ValidateRolesAsync(IReadOnlyList<string> codes, CancellationToken ct)
    {
        if (codes.Count == 0) return null;
        var known = (await store.ListRolesAsync(ct)).Select(r => r.Code).ToHashSet();
        var unknown = codes.Where(c => !known.Contains(c)).ToList();
        return unknown.Count > 0 ? $"Unknown roles: {string.Join(", ", unknown)}" : null;
    }

    private static string? ValidateScopes(IReadOnlyList<ScopeInput> scopes)
    {
        foreach (var s in scopes)
        {
            if (!ScopeTypes.Contains(s.Type)) return $"Unknown scope type '{s.Type}'";
            if ((s.Type == "global") != (s.Ref is null)) return s.Type == "global" ? "A global scope has no reference" : $"Scope '{s.Type}' needs a reference";
        }
        if (scopes.Count != scopes.Distinct().Count()) return "Duplicate scopes";
        if (scopes.Any(s => s.Type == "global") && scopes.Count > 1) return "A global scope cannot be combined with others";
        return null;
    }

    public static string? NormalizePhone(string? phone)
    {
        if (string.IsNullOrWhiteSpace(phone)) return null;
        var digits = new string(phone.Where(c => char.IsDigit(c) || c == '+').ToArray());
        return digits.Length == 0 ? null : digits;
    }

    private static string Json(object? value) => JsonSerializer.Serialize(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
}
