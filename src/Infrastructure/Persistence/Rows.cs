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
    public string NameEn { get; set; } = "";
    public string NameAr { get; set; } = "";
    public string Hierarchy { get; set; } = "";
}

public sealed class PermissionRow
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string Description { get; set; } = "";
}

public sealed class AuditLogRow
{
    public long Id { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
    public Guid? ActorUserId { get; set; }
    public Guid? OnBehalfOfUserId { get; set; }
    public string Action { get; set; } = "";
    public string EntityType { get; set; } = "";
    public string? EntityId { get; set; }
    public string? BeforeData { get; set; }   // raw JSON, stored as jsonb
    public string? AfterData { get; set; }
    public string? IpAddress { get; set; }
    public string? CorrelationId { get; set; }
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

public sealed class PricingRuleRow
{
    public string Key { get; set; } = "";
    public decimal Value { get; set; }
    public string Unit { get; set; } = "";
    public string Description { get; set; } = "";
    public Guid? UpdatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>Columns every master list table shares.</summary>
public interface IMasterRow
{
    Guid Id { get; set; }
    string Code { get; set; }
    string NameEn { get; set; }
    string NameAr { get; set; }
    bool Active { get; set; }
}

public sealed class AreaRow : IMasterRow
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string NameEn { get; set; } = "";
    public string NameAr { get; set; } = "";
    public Guid? ParentId { get; set; }
    public bool Active { get; set; } = true;
}

public sealed class SpecialtyRow : IMasterRow
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string NameEn { get; set; } = "";
    public string NameAr { get; set; } = "";
    public bool Active { get; set; } = true;
}

public sealed class CustomerClassRow : IMasterRow
{
    public Guid Id { get; set; }
    public string Kind { get; set; } = "";
    public string Code { get; set; } = "";
    public string NameEn { get; set; } = "";
    public string NameAr { get; set; } = "";
    public bool Active { get; set; } = true;
}

public sealed class ExpenseTypeRow : IMasterRow
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string NameEn { get; set; } = "";
    public string NameAr { get; set; } = "";
    public bool Active { get; set; } = true;
}

public sealed class ProductLineRow : IMasterRow
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string NameEn { get; set; } = "";
    public string NameAr { get; set; } = "";
    public bool Active { get; set; } = true;
    public int SortOrder { get; set; }
}

public sealed class ProductRow
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public Guid LineId { get; set; }
    public string NameEn { get; set; } = "";
    public string NameAr { get; set; } = "";
    public string? Dose { get; set; }
    public string? Pack { get; set; }
    public decimal PharmacyPrice { get; set; }
    public decimal PublicPrice { get; set; }
    public decimal ProductDiscountPct { get; set; }
    public string? DescriptionEn { get; set; }
    public string? DescriptionAr { get; set; }
    public string? UseEn { get; set; }
    public string? UseAr { get; set; }
    public string? HowToEn { get; set; }
    public string? HowToAr { get; set; }
    public string? StorageEn { get; set; }
    public string? StorageAr { get; set; }
    public string AvailabilityOverride { get; set; } = "auto";
    public bool Active { get; set; } = true;
}

public sealed class PharmacyRow
{
    public Guid Id { get; set; }
    public string SystemCode { get; set; } = "";
    public string Name { get; set; } = "";
    public string? OwnerName { get; set; }
    public string? Phone { get; set; }
    public string? LicenseNo { get; set; }
    public string? CommercialRegister { get; set; }
    public string? TaxNo { get; set; }
    public Guid? AreaId { get; set; }
    public string? Address { get; set; }
    public decimal? Latitude { get; set; }
    public decimal? Longitude { get; set; }
    public bool AppRegistered { get; set; }
    public Guid? AppUserId { get; set; }
    public Guid? AddedBy { get; set; }
    public bool Active { get; set; } = true;
}

public sealed class RegistrationRequestRow
{
    public Guid Id { get; set; }
    public Guid? PharmacyId { get; set; }
    public string? RequestedCode { get; set; }
    public string? Name { get; set; }
    public string? OwnerName { get; set; }
    public string Phone { get; set; } = "";
    public string? LicenseNo { get; set; }
    public string? CommercialRegister { get; set; }
    public string? TaxNo { get; set; }
    public Guid? AreaId { get; set; }
    public string? Address { get; set; }
    public decimal? Latitude { get; set; }
    public decimal? Longitude { get; set; }
    public string Status { get; set; } = "pending";
    public string? Reason { get; set; }
    public Guid? ReviewedBy { get; set; }
    public DateTimeOffset? ReviewedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class PharmacyDocumentRow
{
    public Guid Id { get; set; }
    public Guid? PharmacyId { get; set; }
    public Guid? RegistrationRequestId { get; set; }
    public string Kind { get; set; } = "";
    public string StorageRef { get; set; } = "";
    public string? FileName { get; set; }
}

public sealed class CustomerOrderRow
{
    public Guid Id { get; set; }
    public long OrderNo { get; set; }
    public Guid PharmacyId { get; set; }
    public Guid? PlacedBy { get; set; }
    public bool PlacedByRep { get; set; }
    public Guid? ParentOrderId { get; set; }
    public string Status { get; set; } = "requested";
    public string PaymentMethod { get; set; } = "cash";
    public string? Note { get; set; }
    public decimal GrossTotal { get; set; }
    public decimal ProductDiscountTotal { get; set; }
    public decimal CashDiscountPct { get; set; }
    public decimal CashDiscountAmount { get; set; }
    public string? SpecialDiscountKind { get; set; }
    public decimal? SpecialDiscountValue { get; set; }
    public decimal SpecialDiscountAmount { get; set; }
    public Guid? SpecialDiscountBy { get; set; }
    public DateTimeOffset? SpecialDiscountAt { get; set; }
    public int PointsUsed { get; set; }
    public decimal PointsValue { get; set; }
    public decimal NetTotal { get; set; }
    public string? CancelReason { get; set; }
    public string? RejectReason { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class OrderLineRow
{
    public Guid Id { get; set; }
    public Guid OrderId { get; set; }
    public Guid ProductId { get; set; }
    public int QtyRequested { get; set; }
    public int? QtyAccepted { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal ProductDiscountPct { get; set; }
    public decimal UnitNetPrice { get; set; }
}

public sealed class OrderStatusHistoryRow
{
    public Guid Id { get; set; }
    public Guid OrderId { get; set; }
    public string? FromStatus { get; set; }
    public string ToStatus { get; set; } = "";
    public Guid? ChangedBy { get; set; }
    public string? Reason { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class SavedCartRow
{
    public Guid Id { get; set; }
    public Guid PharmacyId { get; set; }
    public string Name { get; set; } = "";
    public Guid? CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class SavedCartLineRow
{
    public Guid Id { get; set; }
    public Guid CartId { get; set; }
    public Guid ProductId { get; set; }
    public int Qty { get; set; }
}

public sealed class SpecialDiscountRequestRow
{
    public Guid Id { get; set; }
    public Guid OrderId { get; set; }
    public Guid? RequestedBy { get; set; }
    public string? Note { get; set; }
    public string Status { get; set; } = "pending";
    public Guid? DecidedBy { get; set; }
    public string? DecisionKind { get; set; }
    public decimal? DecisionValue { get; set; }
    public string? RejectReason { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
