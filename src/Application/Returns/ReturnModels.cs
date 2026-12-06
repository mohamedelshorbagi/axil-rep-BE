using AxilRep.Application.Admin;

namespace AxilRep.Application.Returns;

public static class ReturnStatus { public const string Submitted = "submitted", Approved = "approved", Rejected = "rejected", Received = "received"; }
public static class ReceivedCondition { public const string Sellable = "sellable", Damaged = "damaged"; }

public sealed record ReturnLineInput(Guid ProductId, int Quantity, DateOnly ExpiryDate, string? BatchNo);
public sealed record SubmitReturnRequest(Guid? PharmacyId, Guid? OrderId, string? Note, IReadOnlyList<ReturnLineInput>? Lines);

public sealed record ReturnLineView(Guid Id, Guid ProductId, string ProductCode, string ProductNameEn, string ProductNameAr, int Quantity, DateOnly ExpiryDate, string? BatchNo,
    Guid? ReplacementProductId, int? ReplacementQuantity, string? ReceivedCondition, int? ReceivedQuantity);
public sealed record ReturnView(Guid Id, long ReturnNo, Guid PharmacyId, string PharmacyName, Guid? PharmacyAreaId, Guid? OrderId, string Status, string? Note,
    DateTimeOffset CreatedAt, Guid? DecidedBy, DateTimeOffset? DecidedAt, string? RejectReason, Guid? ReplacementOrderId, DateTimeOffset? ReceivedAt, IReadOnlyList<ReturnLineView> Lines);
public sealed record ReturnSummary(Guid Id, long ReturnNo, Guid PharmacyId, string PharmacyName, string Status, DateTimeOffset CreatedAt, int LineCount);
public sealed record ReturnPage(IReadOnlyList<ReturnSummary> Items, int Total);
public sealed record ReturnQuery(Guid? PharmacyId, string? Status, int Skip, int Take);
public sealed record ReturnFilter(IReadOnlyList<Guid>? Areas, Guid? OnlyPharmacy);

/// <summary>The replacement tele sales chooses for one returned line. No product = the same product; quantity 0 = no replacement for that line.</summary>
public sealed record ReplacementChoice(Guid LineId, Guid? ProductId, int? Quantity);
public sealed record DecideReturnRequest(bool Approve, string? Reason, IReadOnlyList<ReplacementChoice>? Replacements);
public sealed record ReceiveLine(Guid LineId, string? Condition, int Quantity);
public sealed record ReceiveReturnRequest(IReadOnlyList<ReceiveLine>? Lines, string? Note);

public sealed record NewReturnLine(Guid ProductId, int Quantity, DateOnly ExpiryDate, string? BatchNo);
public sealed record NewReturn(Guid PharmacyId, Guid? OrderId, Guid? SubmittedBy, string? Note, IReadOnlyList<NewReturnLine> Lines);
public sealed record LineReplacement(Guid LineId, Guid ProductId, int Quantity);
public sealed record LineReceipt(Guid LineId, string Condition, int Quantity);
public sealed record ReturnCaller(Guid UserId, bool CanActForPharmacy, IReadOnlyList<string> Scopes);
public enum ReturnOutcome { Ok, NotFound, WrongStatus }

public interface IReturnStore
{
    Task<Guid> CreateAsync(NewReturn r, AuditRecord audit, CancellationToken ct = default);
    Task<ReturnView?> GetAsync(Guid id, CancellationToken ct = default);
    Task<ReturnPage> ListAsync(ReturnQuery q, ReturnFilter f, CancellationToken ct = default);
    /// <summary>submitted → approved (with the chosen replacements and the replacement order) or rejected, in one transaction with the audit row.</summary>
    Task<ReturnOutcome> DecideAsync(Guid id, bool approve, Guid by, string? reason, IReadOnlyList<LineReplacement> replacements, Guid? replacementOrderId, AuditRecord audit, CancellationToken ct = default);
    /// <summary>approved → received with what the warehouse found per line, in one transaction with the audit row.</summary>
    Task<ReturnOutcome> ReceiveAsync(Guid id, Guid by, IReadOnlyList<LineReceipt> lines, AuditRecord audit, CancellationToken ct = default);
}
