using AxilRep.Application.Admin;

namespace AxilRep.Application.Registrations;

public static class RegistrationStatus
{
    public const string Pending = "pending", Approved = "approved", Rejected = "rejected";
}

public static class DocumentKind
{
    public const string License = "license", CommercialRegister = "commercial_register", TaxCard = "tax_card", Other = "other";
    public static readonly string[] Required = [License, CommercialRegister, TaxCard];
    public static readonly string[] All = [License, CommercialRegister, TaxCard, Other];
}

public sealed class RegistrationOptions
{
    public const string SectionName = "Registration";
    /// <summary>Largest accepted document (bytes). Default 5 MB.</summary>
    public int MaxFileBytes { get; set; } = 5 * 1024 * 1024;
    /// <summary>Requests per IP per hour on the public registration endpoints.</summary>
    public int RateLimitPerHour { get; set; } = 20;
}

/// <summary>What the pharmacy sends. Either <see cref="RequestedCode"/> (an existing pharmacy) or the details of a new pharmacy.</summary>
public sealed record RegistrationInput(
    string? Phone, string? RequestedCode, string? Name, string? OwnerName, string? LicenseNo, string? CommercialRegister, string? TaxNo,
    Guid? AreaId, string? Address, decimal? Latitude, decimal? Longitude);

public sealed record DocumentUpload(string Kind, string? FileName, byte[] Content);

public sealed record RegistrationDocument(Guid Id, string Kind, string? FileName);

public sealed record RegistrationRequest(
    Guid Id, Guid? PharmacyId, string? RequestedCode, string? Name, string? OwnerName, string Phone, string? LicenseNo, string? CommercialRegister, string? TaxNo,
    Guid? AreaId, string? Address, decimal? Latitude, decimal? Longitude, string Status, string? Reason, Guid? ReviewedBy, DateTimeOffset? ReviewedAt,
    DateTimeOffset CreatedAt, IReadOnlyList<RegistrationDocument> Documents);

/// <summary>A row of the review list. PossibleMatch is true when a pending request resembles an existing pharmacy without an account.</summary>
public sealed record RegistrationListItem(RegistrationRequest Request, bool PossibleMatch);

public sealed record PharmacyMatch(Guid Id, string SystemCode, string Name, string? Phone, string? Address, IReadOnlyList<string> MatchedOn);

public sealed record RegistrationDetail(RegistrationRequest Request, IReadOnlyList<PharmacyMatch> Matches, PharmacyMatch? RequestedPharmacy);

/// <summary>What the applicant may see about their own request.</summary>
public sealed record RegistrationStatusView(Guid Id, string Status, string? Reason, DateTimeOffset CreatedAt, DateTimeOffset? ReviewedAt);

public sealed record RegistrationQuery(string? Status = null, string? Search = null, int Skip = 0, int Take = 20);

public sealed record RegistrationPage(IReadOnlyList<RegistrationListItem> Items, int Total);

public sealed record PharmacyRef(Guid Id, string SystemCode, string Name, string? Phone, bool AppRegistered);

public sealed record AcceptInput(Guid? PharmacyId = null, string? NewCode = null);

public sealed record AcceptResult(RegistrationDetail Detail, Guid PharmacyId, string SystemCode, bool PasswordLinkSent);

public sealed record RejectInput(string? Reason, bool SendSms = false);

public sealed record RejectResult(RegistrationDetail Detail, bool SmsSent);

public sealed record NewRegistration(
    Guid Id, Guid? PharmacyId, string? RequestedCode, string? Name, string? OwnerName, string Phone, string? LicenseNo, string? CommercialRegister, string? TaxNo,
    Guid? AreaId, string? Address, decimal? Latitude, decimal? Longitude);

public sealed record StoredDocument(string Kind, string StorageRef, string? FileName);

public enum ApproveOutcome { Approved, NotPending, PharmacyTaken, PharmacyNotFound, CodeTaken, PhoneInUse }

public sealed record ApproveCommand(Guid RequestId, Guid? ExistingPharmacyId, string? NewCode, Guid Reviewer);

public sealed record ApproveResult(ApproveOutcome Outcome, Guid UserId = default, Guid PharmacyId = default, string? SystemCode = null);

public interface IRegistrationStore
{
    Task<PharmacyRef?> FindPharmacyByCodeAsync(string code, CancellationToken ct = default);
    Task<PharmacyRef?> GetPharmacyAsync(Guid id, CancellationToken ct = default);
    Task<bool> AreaExistsAsync(Guid areaId, CancellationToken ct = default);
    Task<bool> HasPendingAsync(string phone, Guid? pharmacyId, CancellationToken ct = default);
    Task<bool> PhoneHasAccountAsync(string phone, CancellationToken ct = default);

    Task CreateAsync(NewRegistration request, IReadOnlyList<StoredDocument> documents, AuditRecord audit, CancellationToken ct = default);
    Task<RegistrationPage> ListAsync(RegistrationQuery query, CancellationToken ct = default);
    Task<RegistrationRequest?> GetAsync(Guid id, CancellationToken ct = default);
    /// <summary>Existing pharmacies without an account that resemble the request (same phone, license, tax number or a similar name).</summary>
    Task<IReadOnlyList<PharmacyMatch>> FindMatchesAsync(RegistrationRequest request, CancellationToken ct = default);
    Task<string?> GetDocumentRefAsync(Guid requestId, Guid documentId, CancellationToken ct = default);

    /// <summary>Creates the pharmacy when needed, its sign-in account and scope, marks the request approved and writes the audit row, all in one transaction.</summary>
    Task<ApproveResult> ApproveAsync(ApproveCommand command, AuditRecord audit, CancellationToken ct = default);
    /// <summary>False when the request is not pending any more. The status change and its audit row are saved together.</summary>
    Task<bool> RejectAsync(Guid id, string reason, Guid reviewer, AuditRecord audit, CancellationToken ct = default);
}

/// <summary>Where uploaded documents live. The local-disk implementation is the default; a cloud store replaces it (AXILR-125 adds retention and access rules).</summary>
public interface IDocumentStorage
{
    Task<string> SaveAsync(string folder, byte[] content, string extension, CancellationToken ct = default);
    Task<Stream?> OpenAsync(string storageRef, CancellationToken ct = default);
    Task DeleteAsync(string storageRef, CancellationToken ct = default);
}

/// <summary>Raised by the store when the database's unique pending-request index rejects a racing duplicate.</summary>
public sealed class DuplicatePendingException : Exception;
