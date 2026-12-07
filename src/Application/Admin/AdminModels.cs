namespace AxilRep.Application.Admin;

public sealed record ScopeInput(string Type, Guid? Ref);

public sealed record UserSummary(
    Guid Id, string FullName, string? Email, string? Phone, string Locale, bool IsActive, bool MustSetPassword,
    Guid? ManagerId, DateTimeOffset? LastLoginAt, IReadOnlyList<string> Roles, IReadOnlyList<ScopeInput> Scopes);

public sealed record UserPage(IReadOnlyList<UserSummary> Items, int Total);

public sealed record CreateUserRequest(
    string FullName, string? Email, string? Phone, string? Locale, Guid? ManagerId,
    IReadOnlyList<string>? RoleCodes, IReadOnlyList<ScopeInput>? Scopes);

public sealed record UpdateUserRequest(string FullName, string? Email, string? Phone, string? Locale, Guid? ManagerId);

public sealed record CreateUserResult(UserSummary User, bool PasswordLinkSent);

public sealed record RoleInfo(Guid Id, string Code, string NameEn, string NameAr, string Hierarchy, IReadOnlyList<string> Permissions);
public sealed record PermissionInfo(string Code, string Description);

/// <summary>Who did what, to what. The store fills before/after for changes it can read.</summary>
public sealed record AuditRecord(
    Guid? ActorUserId, string Action, string EntityType, string? EntityId,
    string? BeforeJson = null, string? AfterJson = null, string? Ip = null, string? CorrelationId = null, Guid? OnBehalfOfUserId = null);

public sealed record AuditEntry(
    long Id, DateTimeOffset OccurredAt, Guid? ActorUserId, string? ActorName, string Action, string EntityType, string? EntityId,
    string? BeforeJson, string? AfterJson, string? Ip, Guid? OnBehalfOfUserId = null);

public sealed record AuditQuery(
    string? EntityType = null, string? EntityId = null, Guid? ActorUserId = null, string? Action = null,
    DateTimeOffset? From = null, DateTimeOffset? To = null, int Skip = 0, int Take = 50);

public sealed record AuditPage(IReadOnlyList<AuditEntry> Items, int Total);

public enum AdminError { NotFound, Conflict, Invalid, Forbidden }

public sealed record AdminResult<T>(T? Value, AdminError? Error, string? Message)
{
    public bool Succeeded => Error is null;
    public static AdminResult<T> Ok(T value) => new(value, null, null);
    public static AdminResult<T> Fail(AdminError error, string message) => new(default, error, message);
}
