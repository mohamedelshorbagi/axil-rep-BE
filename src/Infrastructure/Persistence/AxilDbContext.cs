using AxilRep.Domain.Identity;
using AxilRep.Domain.Notifications;
using AxilRep.Domain.Sms;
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
    public DbSet<SmsMessage> SmsMessages => Set<SmsMessage>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<DeviceToken> DeviceTokens => Set<DeviceToken>();
    public DbSet<CompanySettingRow> CompanySettings => Set<CompanySettingRow>();
    public DbSet<AppModuleRow> AppModules => Set<AppModuleRow>();
    public DbSet<AuditLogRow> AuditLog => Set<AuditLogRow>();
    public DbSet<PricingRuleRow> PricingRules => Set<PricingRuleRow>();
    public DbSet<AreaRow> Areas => Set<AreaRow>();
    public DbSet<SpecialtyRow> Specialties => Set<SpecialtyRow>();
    public DbSet<CustomerClassRow> CustomerClasses => Set<CustomerClassRow>();
    public DbSet<ExpenseTypeRow> ExpenseTypes => Set<ExpenseTypeRow>();
    public DbSet<ProductLineRow> ProductLines => Set<ProductLineRow>();
    public DbSet<ProductRow> Products => Set<ProductRow>();
    public DbSet<PharmacyRow> Pharmacies => Set<PharmacyRow>();
    public DbSet<RegistrationRequestRow> RegistrationRequests => Set<RegistrationRequestRow>();
    public DbSet<PharmacyDocumentRow> PharmacyDocuments => Set<PharmacyDocumentRow>();
    public DbSet<CustomerOrderRow> Orders => Set<CustomerOrderRow>();
    public DbSet<OrderLineRow> OrderLines => Set<OrderLineRow>();
    public DbSet<OrderStatusHistoryRow> OrderStatusHistory => Set<OrderStatusHistoryRow>();
    public DbSet<SpecialDiscountRequestRow> SpecialDiscountRequests => Set<SpecialDiscountRequestRow>();
    public DbSet<SavedCartRow> SavedCarts => Set<SavedCartRow>();
    public DbSet<SavedCartLineRow> SavedCartLines => Set<SavedCartLineRow>();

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
            e.Property(x => x.NameEn).HasColumnName("name_en");
            e.Property(x => x.NameAr).HasColumnName("name_ar");
            e.Property(x => x.Hierarchy).HasColumnName("hierarchy");
        });

        b.Entity<PermissionRow>(e =>
        {
            e.ToTable("permission").HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.Code).HasColumnName("code");
            e.Property(x => x.Description).HasColumnName("description");
        });

        b.Entity<PricingRuleRow>(e =>
        {
            e.ToTable("pricing_rule").HasKey(x => x.Key);
            e.Property(x => x.Key).HasColumnName("key");
            e.Property(x => x.Value).HasColumnName("value");
            e.Property(x => x.Unit).HasColumnName("unit");
            e.Property(x => x.Description).HasColumnName("description");
            e.Property(x => x.UpdatedBy).HasColumnName("updated_by");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
        });

        MapMaster<AreaRow>(b, "area", e => e.Property(x => x.ParentId).HasColumnName("parent_id"));
        MapMaster<SpecialtyRow>(b, "specialty");
        MapMaster<CustomerClassRow>(b, "customer_class", e => e.Property(x => x.Kind).HasColumnName("kind"));
        MapMaster<ExpenseTypeRow>(b, "expense_type");
        MapMaster<ProductLineRow>(b, "product_line", e => e.Property(x => x.SortOrder).HasColumnName("sort_order"));

        b.Entity<ProductRow>(e =>
        {
            e.ToTable("product").HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.Code).HasColumnName("code");
            e.Property(x => x.LineId).HasColumnName("line_id");
            e.Property(x => x.NameEn).HasColumnName("name_en");
            e.Property(x => x.NameAr).HasColumnName("name_ar");
            e.Property(x => x.Dose).HasColumnName("dose");
            e.Property(x => x.Pack).HasColumnName("pack");
            e.Property(x => x.PharmacyPrice).HasColumnName("pharmacy_price");
            e.Property(x => x.PublicPrice).HasColumnName("public_price");
            e.Property(x => x.ProductDiscountPct).HasColumnName("product_discount_pct");
            e.Property(x => x.DescriptionEn).HasColumnName("description_en");
            e.Property(x => x.DescriptionAr).HasColumnName("description_ar");
            e.Property(x => x.UseEn).HasColumnName("use_en");
            e.Property(x => x.UseAr).HasColumnName("use_ar");
            e.Property(x => x.HowToEn).HasColumnName("how_to_en");
            e.Property(x => x.HowToAr).HasColumnName("how_to_ar");
            e.Property(x => x.StorageEn).HasColumnName("storage_en");
            e.Property(x => x.StorageAr).HasColumnName("storage_ar");
            e.Property(x => x.AvailabilityOverride).HasColumnName("availability_override");
            e.Property(x => x.Active).HasColumnName("active");
        });

        b.Entity<PharmacyRow>(e =>
        {
            e.ToTable("pharmacy").HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.SystemCode).HasColumnName("system_code");
            e.Property(x => x.Name).HasColumnName("name");
            e.Property(x => x.OwnerName).HasColumnName("owner_name");
            e.Property(x => x.Phone).HasColumnName("phone");
            e.Property(x => x.LicenseNo).HasColumnName("license_no");
            e.Property(x => x.CommercialRegister).HasColumnName("commercial_register");
            e.Property(x => x.TaxNo).HasColumnName("tax_no");
            e.Property(x => x.AreaId).HasColumnName("area_id");
            e.Property(x => x.Address).HasColumnName("address");
            e.Property(x => x.Latitude).HasColumnName("latitude");
            e.Property(x => x.Longitude).HasColumnName("longitude");
            e.Property(x => x.AppRegistered).HasColumnName("app_registered");
            e.Property(x => x.AppUserId).HasColumnName("app_user_id");
            e.Property(x => x.AddedBy).HasColumnName("added_by");
            e.Property(x => x.Active).HasColumnName("active");
        });

        b.Entity<CustomerOrderRow>(e =>
        {
            e.ToTable("customer_order").HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.OrderNo).HasColumnName("order_no").ValueGeneratedOnAdd();
            e.Property(x => x.PharmacyId).HasColumnName("pharmacy_id");
            e.Property(x => x.PlacedBy).HasColumnName("placed_by");
            e.Property(x => x.PlacedByRep).HasColumnName("placed_by_rep");
            e.Property(x => x.ParentOrderId).HasColumnName("parent_order_id");
            e.Property(x => x.Status).HasColumnName("status");
            e.Property(x => x.PaymentMethod).HasColumnName("payment_method");
            e.Property(x => x.Note).HasColumnName("note");
            e.Property(x => x.GrossTotal).HasColumnName("gross_total");
            e.Property(x => x.ProductDiscountTotal).HasColumnName("product_discount_total");
            e.Property(x => x.CashDiscountPct).HasColumnName("cash_discount_pct");
            e.Property(x => x.CashDiscountAmount).HasColumnName("cash_discount_amount");
            e.Property(x => x.SpecialDiscountAmount).HasColumnName("special_discount_amount");
            e.Property(x => x.PointsUsed).HasColumnName("points_used");
            e.Property(x => x.PointsValue).HasColumnName("points_value");
            e.Property(x => x.NetTotal).HasColumnName("net_total");
            e.Property(x => x.SpecialDiscountKind).HasColumnName("special_discount_kind");
            e.Property(x => x.SpecialDiscountValue).HasColumnName("special_discount_value");
            e.Property(x => x.SpecialDiscountBy).HasColumnName("special_discount_by");
            e.Property(x => x.SpecialDiscountAt).HasColumnName("special_discount_at");
            e.Property(x => x.CancelReason).HasColumnName("cancel_reason");
            e.Property(x => x.RejectReason).HasColumnName("reject_reason");
            e.Property(x => x.CreatedAt).HasColumnName("created_at").ValueGeneratedOnAdd().HasDefaultValueSql("now()");
        });

        b.Entity<OrderLineRow>(e =>
        {
            e.ToTable("order_line").HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.OrderId).HasColumnName("order_id");
            e.Property(x => x.ProductId).HasColumnName("product_id");
            e.Property(x => x.QtyRequested).HasColumnName("qty_requested");
            e.Property(x => x.QtyAccepted).HasColumnName("qty_accepted");
            e.Property(x => x.UnitPrice).HasColumnName("unit_price");
            e.Property(x => x.ProductDiscountPct).HasColumnName("product_discount_pct");
            e.Property(x => x.UnitNetPrice).HasColumnName("unit_net_price");
        });

        b.Entity<SpecialDiscountRequestRow>(e =>
        {
            e.ToTable("special_discount_request").HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.OrderId).HasColumnName("order_id");
            e.Property(x => x.RequestedBy).HasColumnName("requested_by");
            e.Property(x => x.Note).HasColumnName("note");
            e.Property(x => x.Status).HasColumnName("status");
            e.Property(x => x.DecidedBy).HasColumnName("decided_by");
            e.Property(x => x.DecisionKind).HasColumnName("decision_kind");
            e.Property(x => x.DecisionValue).HasColumnName("decision_value");
            e.Property(x => x.RejectReason).HasColumnName("reject_reason");
            e.Property(x => x.DecidedAt).HasColumnName("decided_at");
            e.Property(x => x.CreatedAt).HasColumnName("created_at").ValueGeneratedOnAdd().HasDefaultValueSql("now()");
        });

        b.Entity<OrderStatusHistoryRow>(e =>
        {
            e.ToTable("order_status_history").HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.OrderId).HasColumnName("order_id");
            e.Property(x => x.FromStatus).HasColumnName("from_status");
            e.Property(x => x.ToStatus).HasColumnName("to_status");
            e.Property(x => x.ChangedBy).HasColumnName("changed_by");
            e.Property(x => x.Reason).HasColumnName("reason");
            e.Property(x => x.CreatedAt).HasColumnName("created_at").ValueGeneratedOnAdd().HasDefaultValueSql("now()");
        });

        b.Entity<SavedCartRow>(e =>
        {
            e.ToTable("saved_cart").HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.PharmacyId).HasColumnName("pharmacy_id");
            e.Property(x => x.Name).HasColumnName("name");
            e.Property(x => x.CreatedBy).HasColumnName("created_by");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
        });

        b.Entity<SavedCartLineRow>(e =>
        {
            e.ToTable("saved_cart_line").HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.CartId).HasColumnName("cart_id");
            e.Property(x => x.ProductId).HasColumnName("product_id");
            e.Property(x => x.Qty).HasColumnName("qty");
        });

        b.Entity<RegistrationRequestRow>(e =>
        {
            e.ToTable("registration_request").HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.PharmacyId).HasColumnName("pharmacy_id");
            e.Property(x => x.RequestedCode).HasColumnName("requested_code");
            e.Property(x => x.Name).HasColumnName("name");
            e.Property(x => x.OwnerName).HasColumnName("owner_name");
            e.Property(x => x.Phone).HasColumnName("phone");
            e.Property(x => x.LicenseNo).HasColumnName("license_no");
            e.Property(x => x.CommercialRegister).HasColumnName("commercial_register");
            e.Property(x => x.TaxNo).HasColumnName("tax_no");
            e.Property(x => x.AreaId).HasColumnName("area_id");
            e.Property(x => x.Address).HasColumnName("address");
            e.Property(x => x.Latitude).HasColumnName("latitude");
            e.Property(x => x.Longitude).HasColumnName("longitude");
            e.Property(x => x.Status).HasColumnName("status");
            e.Property(x => x.Reason).HasColumnName("reason");
            e.Property(x => x.ReviewedBy).HasColumnName("reviewed_by");
            e.Property(x => x.ReviewedAt).HasColumnName("reviewed_at");
            e.Property(x => x.CreatedAt).HasColumnName("created_at").ValueGeneratedOnAdd().HasDefaultValueSql("now()");
        });

        b.Entity<PharmacyDocumentRow>(e =>
        {
            e.ToTable("pharmacy_document").HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.PharmacyId).HasColumnName("pharmacy_id");
            e.Property(x => x.RegistrationRequestId).HasColumnName("registration_request_id");
            e.Property(x => x.Kind).HasColumnName("kind");
            e.Property(x => x.StorageRef).HasColumnName("storage_ref");
            e.Property(x => x.FileName).HasColumnName("file_name");
        });

        b.Entity<AuditLogRow>(e =>
        {
            e.ToTable("audit_log").HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
            e.Property(x => x.OccurredAt).HasColumnName("occurred_at");
            e.Property(x => x.ActorUserId).HasColumnName("actor_user_id");
            e.Property(x => x.OnBehalfOfUserId).HasColumnName("on_behalf_of_user_id");
            e.Property(x => x.Action).HasColumnName("action");
            e.Property(x => x.EntityType).HasColumnName("entity_type");
            e.Property(x => x.EntityId).HasColumnName("entity_id");
            e.Property(x => x.BeforeData).HasColumnName("before_data").HasColumnType("jsonb");
            e.Property(x => x.AfterData).HasColumnName("after_data").HasColumnType("jsonb");
            e.Property(x => x.IpAddress).HasColumnName("ip_address");
            e.Property(x => x.CorrelationId).HasColumnName("correlation_id");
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

        b.Entity<SmsMessage>(e =>
        {
            e.ToTable("sms_messages").HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.RecipientPhone).HasColumnName("recipient_phone");
            e.Property(x => x.UserId).HasColumnName("user_id");
            e.Property(x => x.PharmacyId).HasColumnName("pharmacy_id");
            e.Property(x => x.EventType).HasColumnName("event_type");
            e.Property(x => x.Body).HasColumnName("body");
            e.Property(x => x.Language).HasColumnName("language");
            e.Property(x => x.Provider).HasColumnName("provider");
            e.Property(x => x.ProviderMessageId).HasColumnName("provider_message_id");
            e.Property(x => x.Status).HasColumnName("status")
                .HasConversion(v => v.ToString().ToLowerInvariant(), v => Enum.Parse<SmsStatus>(v, true));
            e.Property(x => x.Error).HasColumnName("error");
            e.Property(x => x.Attempts).HasColumnName("attempts");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.Property(x => x.SentAt).HasColumnName("sent_at");
            e.Property(x => x.DeliveredAt).HasColumnName("delivered_at");
        });

        b.Entity<Notification>(e =>
        {
            e.ToTable("notification").HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.UserId).HasColumnName("user_id");
            e.Property(x => x.EventType).HasColumnName("event_type");
            e.Property(x => x.TitleEn).HasColumnName("title_en");
            e.Property(x => x.TitleAr).HasColumnName("title_ar");
            e.Property(x => x.BodyEn).HasColumnName("body_en");
            e.Property(x => x.BodyAr).HasColumnName("body_ar");
            e.Property(x => x.RefType).HasColumnName("ref_type");
            e.Property(x => x.RefId).HasColumnName("ref_id");
            e.Property(x => x.ReadAt).HasColumnName("read_at");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
        });

        b.Entity<DeviceToken>(e =>
        {
            e.ToTable("device_token").HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.UserId).HasColumnName("user_id");
            e.Property(x => x.Platform).HasColumnName("platform");
            e.Property(x => x.Token).HasColumnName("token");
            e.Property(x => x.LastSeenAt).HasColumnName("last_seen_at");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
        });

        b.Entity<CompanySettingRow>(e =>
        {
            e.ToTable("company_setting").HasKey(x => x.Key);
            e.Property(x => x.Key).HasColumnName("key");
            e.Property(x => x.Value).HasColumnName("value").HasColumnType("jsonb");
            e.Property(x => x.UpdatedBy).HasColumnName("updated_by");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
        });

        b.Entity<AppModuleRow>(e =>
        {
            e.ToTable("app_module").HasKey(x => x.Code);
            e.Property(x => x.Code).HasColumnName("code");
            e.Property(x => x.NameEn).HasColumnName("name_en");
            e.Property(x => x.NameAr).HasColumnName("name_ar");
            e.Property(x => x.Enabled).HasColumnName("enabled");
            e.Property(x => x.SortOrder).HasColumnName("sort_order");
            e.Property(x => x.UpdatedBy).HasColumnName("updated_by");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
        });
    }

    private static void MapMaster<T>(ModelBuilder b, string table, Action<Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<T>>? extra = null)
        where T : class, IMasterRow
    {
        b.Entity<T>(e =>
        {
            e.ToTable(table).HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.Code).HasColumnName("code");
            e.Property(x => x.NameEn).HasColumnName("name_en");
            e.Property(x => x.NameAr).HasColumnName("name_ar");
            e.Property(x => x.Active).HasColumnName("active");
            extra?.Invoke(e);
        });
    }
}
