namespace AxilRep.Infrastructure.Persistence;

// Row classes mirror the tables owned by axil-rep-DB. EF Core only maps and queries; there are no EF migrations.
public sealed class UserRow
{
    public Guid Id { get; set; }
    public string FullName { get; set; } = "";
    public string? Email { get; set; }
    public string? Phone { get; set; }
    public string? PasswordHash { get; set; }
    public bool MustSetPassword { get; set; }
    public bool IsActive { get; set; }
    public string Locale { get; set; } = "en";
    public Guid? ManagerId { get; set; }
    public DateTimeOffset? LastLoginAt { get; set; }
}

public sealed class RoleRow
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
}

public sealed class PermissionRow
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
}

public sealed class RolePermissionRow
{
    public Guid RoleId { get; set; }
    public Guid PermissionId { get; set; }
}

public sealed class UserRoleRow
{
    public Guid UserId { get; set; }
    public Guid RoleId { get; set; }
}

public sealed class UserScopeRow
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public string ScopeType { get; set; } = "";
    public Guid? ScopeRef { get; set; }
}

public sealed class CompanySettingRow
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "null";   // raw JSON, stored as jsonb
    public Guid? UpdatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class AppModuleRow
{
    public string Code { get; set; } = "";
    public string NameEn { get; set; } = "";
    public string NameAr { get; set; } = "";
    public bool Enabled { get; set; }
    public int SortOrder { get; set; }
    public Guid? UpdatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
