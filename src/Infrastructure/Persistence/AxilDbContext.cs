using AxilRep.Domain.Identity;
using Microsoft.EntityFrameworkCore;

namespace AxilRep.Infrastructure.Persistence;

public sealed class AxilDbContext(DbContextOptions<AxilDbContext> options) : DbContext(options)
{
    public DbSet<UserRow> Users => Set<UserRow>();
    public DbSet<RoleRow> Roles => Set<RoleRow>();
    public DbSet<PermissionRow> Permissions => Set<PermissionRow>();
    public DbSet<RolePermissionRow> RolePermissions => Set<RolePermissionRow>();
    public DbSet<UserRoleRow> UserRoles => Set<UserRoleRow>();
    public DbSet<UserScopeRow> UserScopes => Set<UserScopeRow>();
    public DbSet<RefreshSession> RefreshSessions => Set<RefreshSession>();
    public DbSet<PasswordToken> PasswordTokens => Set<PasswordToken>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<UserRow>(e =>
        {
            e.ToTable("app_user").HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.FullName).HasColumnName("full_name");
            e.Property(x => x.Email).HasColumnName("email");
            e.Property(x => x.Phone).HasColumnName("phone");
            e.Property(x => x.PasswordHash).HasColumnName("password_hash");
            e.Property(x => x.MustSetPassword).HasColumnName("must_set_password");
            e.Property(x => x.IsActive).HasColumnName("is_active");
            e.Property(x => x.Locale).HasColumnName("locale");
            e.Property(x => x.ManagerId).HasColumnName("manager_id");
            e.Property(x => x.LastLoginAt).HasColumnName("last_login_at");
        });

        b.Entity<RoleRow>(e =>
        {
            e.ToTable("role").HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.Code).HasColumnName("code");
        });

        b.Entity<PermissionRow>(e =>
        {
            e.ToTable("permission").HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.Code).HasColumnName("code");
        });

        b.Entity<RolePermissionRow>(e =>
        {
            e.ToTable("role_permission").HasKey(x => new { x.RoleId, x.PermissionId });
            e.Property(x => x.RoleId).HasColumnName("role_id");
            e.Property(x => x.PermissionId).HasColumnName("permission_id");
        });

        b.Entity<UserRoleRow>(e =>
        {
            e.ToTable("user_role").HasKey(x => new { x.UserId, x.RoleId });
            e.Property(x => x.UserId).HasColumnName("user_id");
            e.Property(x => x.RoleId).HasColumnName("role_id");
        });

        b.Entity<UserScopeRow>(e =>
        {
            e.ToTable("user_scope").HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.UserId).HasColumnName("user_id");
            e.Property(x => x.ScopeType).HasColumnName("scope_type");
            e.Property(x => x.ScopeRef).HasColumnName("scope_ref");
        });

        b.Entity<RefreshSession>(e =>
        {
            e.ToTable("refresh_session").HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.UserId).HasColumnName("user_id");
            e.Property(x => x.FamilyId).HasColumnName("family_id");
            e.Property(x => x.TokenHash).HasColumnName("token_hash");
            e.Property(x => x.IssuedAt).HasColumnName("issued_at");
            e.Property(x => x.ExpiresAt).HasColumnName("expires_at");
            e.Property(x => x.RevokedAt).HasColumnName("revoked_at");
            e.Property(x => x.ReplacedBy).HasColumnName("replaced_by");
            e.Property(x => x.DeviceInfo).HasColumnName("device_info");
        });

        b.Entity<PasswordToken>(e =>
        {
            e.ToTable("password_token").HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.UserId).HasColumnName("user_id");
            e.Property(x => x.Purpose).HasColumnName("purpose");
            e.Property(x => x.TokenHash).HasColumnName("token_hash");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.Property(x => x.ExpiresAt).HasColumnName("expires_at");
            e.Property(x => x.UsedAt).HasColumnName("used_at");
        });
    }
}
