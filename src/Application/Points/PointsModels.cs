using AxilRep.Application.Admin;

namespace AxilRep.Application.Points;

public sealed record PointsCaller(Guid UserId, bool CanActForPharmacy, bool CanManage, IReadOnlyList<string> Scopes);
public sealed record PointsRates(decimal EgpPerPoint, decimal PointValueEgp, int ExpiryMonths);
public sealed record PointsSummary(Guid PharmacyId, int Balance, decimal BalanceEgp, decimal EgpPerPoint, decimal PointValueEgp, int ExpiryMonths, DateTimeOffset? NextExpiry);
public sealed record LedgerEntry(long Id, string Type, int Points, string? RefType, Guid? RefId, DateTimeOffset? ExpiresAt, string? Note, DateTimeOffset CreatedAt);
public sealed record LedgerPage(IReadOnlyList<LedgerEntry> Items, int Total);
public sealed record AdjustPointsRequest(Guid PharmacyId, int Points, string? Note);
public sealed record ExpireResult(int Entries, int Points, int Skipped);

public sealed record SubmitInvoiceRequest(Guid? PharmacyId, string? SupplierName, string? InvoiceNo, DateOnly InvoiceDate, decimal Amount, Guid FileId);
public sealed record InvoiceView(Guid Id, Guid PharmacyId, string PharmacyName, Guid? PharmacyAreaId, string SupplierName, string InvoiceNo, DateOnly InvoiceDate, decimal Amount, Guid FileId,
    string Status, Guid? DecidedBy, DateTimeOffset? DecidedAt, string? RejectReason, int? PointsAwarded, DateTimeOffset CreatedAt, IReadOnlyList<Guid> Duplicates);
public sealed record InvoiceQuery(Guid? PharmacyId, string? Status, int Skip, int Take);
public sealed record InvoicePage(IReadOnlyList<InvoiceView> Items, int Total);
public sealed record DecideInvoiceRequest(bool Approve, string? Reason);
public sealed record NewInvoice(Guid Id, Guid PharmacyId, string SupplierName, string InvoiceNo, DateOnly InvoiceDate, decimal Amount, Guid FileId);
public sealed record InvoiceFilter(IReadOnlyList<Guid>? Areas, Guid? OnlyPharmacy);
public enum InvoiceOutcome { Ok, NotFound, NotSubmitted }
public enum AdjustOutcome { Ok, WouldGoBelowZero }

public interface IPointsStore
{
    Task<int> BalanceAsync(Guid pharmacyId, CancellationToken ct = default);
    Task<DateTimeOffset?> NextExpiryAsync(Guid pharmacyId, DateTimeOffset now, CancellationToken ct = default);
    Task<LedgerPage> LedgerAsync(Guid pharmacyId, int skip, int take, CancellationToken ct = default);
    /// <summary>Appends an earned entry for the order; false when the order already earned (each order earns once).</summary>
    Task<bool> EarnForOrderAsync(Guid pharmacyId, Guid orderId, int points, DateTimeOffset expiresAt, CancellationToken ct = default);
    /// <summary>Returns the points an order redeemed when it is cancelled or rejected (once). Zero when nothing was redeemed or it was already returned.</summary>
    Task<int> RefundOrderAsync(Guid pharmacyId, Guid orderId, CancellationToken ct = default);
    Task<AdjustOutcome> AdjustAsync(Guid pharmacyId, int points, string note, Guid by, AuditRecord audit, CancellationToken ct = default);
    /// <summary>Expires every earned entry past its date that was not spent, oldest spent first. Each entry lapses in its own transaction.</summary>
    Task<ExpireResult> ExpireDueAsync(DateTimeOffset now, CancellationToken ct = default);

    Task<IReadOnlyList<Guid>> DuplicateInvoicesAsync(string supplier, string invoiceNo, Guid? exceptId, CancellationToken ct = default);
    Task<bool> InvoiceFileUsableAsync(Guid fileId, CancellationToken ct = default);
    Task<Guid?> CreateInvoiceAsync(NewInvoice i, AuditRecord audit, CancellationToken ct = default);
    Task<InvoiceView?> GetInvoiceAsync(Guid id, CancellationToken ct = default);
    Task<InvoicePage> ListInvoicesAsync(InvoiceQuery q, InvoiceFilter f, CancellationToken ct = default);
    /// <summary>Decides a submitted invoice; an approval also appends the earned entry (expiring at <paramref name="expiresAt"/>) in the same transaction.</summary>
    Task<InvoiceOutcome> DecideInvoiceAsync(Guid id, bool approve, Guid by, string? reason, int points, DateTimeOffset expiresAt, AuditRecord audit, CancellationToken ct = default);
}
