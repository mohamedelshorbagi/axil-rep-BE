using AxilRep.Application.Admin;

namespace AxilRep.Application.Targets;

public static class TargetMetric
{
    public const string Value = "value", Visits = "visits", Coverage = "coverage";
    public static readonly string[] All = [Value, Visits, Coverage];
}

public sealed record TargetCaller(Guid UserId, bool CanManage, IReadOnlyList<string> Scopes);
public sealed record SetTargetRequest(DateOnly PeriodStart, DateOnly PeriodEnd, Guid RepId, string? Metric, decimal Amount);
public sealed record TargetUploadRow(string? RepEmail, string? Metric, decimal? Amount);
public sealed record TargetUploadRequest(DateOnly PeriodStart, DateOnly PeriodEnd, IReadOnlyList<TargetUploadRow>? Rows);
public sealed record TargetRep(Guid Id, string Name, bool Active, IReadOnlyList<Guid> Areas);
public sealed record TargetPreviewRow(int Line, string? RepEmail, string? Metric, decimal? Amount, Guid? RepId, decimal? ExistingAmount, string? Error);
/// <summary>Replaces counts the rows that overwrite a target already set for that rep, metric and period — the screen warns before saving.</summary>
public sealed record TargetPreview(IReadOnlyList<TargetPreviewRow> Rows, int Valid, int Invalid, int Replaces);
public sealed record NewTarget(Guid RepId, string Metric, decimal Amount);
public sealed record TargetLine(Guid RepId, string RepName, string Metric, decimal Amount, decimal Achieved, decimal? Percent);
public sealed record TargetReport(DateOnly PeriodStart, DateOnly PeriodEnd, IReadOnlyList<TargetLine> Lines);
/// <summary>Reps the caller may see: null Areas = all reps; OnlyRep = just that rep.</summary>
public sealed record TargetFilter(IReadOnlyList<Guid>? Areas, Guid? OnlyRep);

public interface ITargetStore
{
    Task<IReadOnlyDictionary<string, TargetRep>> FindRepsByEmailAsync(IReadOnlyList<string> emails, CancellationToken ct = default);
    Task<TargetRep?> GetRepAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyDictionary<(Guid Rep, string Metric), decimal>> ExistingAsync(DateOnly start, DateOnly end, IReadOnlyList<Guid> reps, CancellationToken ct = default);
    /// <summary>Finds or creates the period and saves every target (a target already there is replaced), in one transaction with the audit row.</summary>
    Task<int> UpsertAsync(DateOnly start, DateOnly end, IReadOnlyList<NewTarget> targets, Guid by, AuditRecord audit, CancellationToken ct = default);
    Task<IReadOnlyList<TargetLine>> ReportAsync(DateOnly start, DateOnly end, TargetFilter f, Guid? repId, CancellationToken ct = default);
}

public sealed record ExpenseInput(Guid ExpenseTypeId, decimal Amount, DateOnly ExpenseDate, string? Description, Guid ReceiptFileId, Guid? ClientClaimId);
public sealed record ExpenseView(Guid Id, Guid RepId, string RepName, Guid ExpenseTypeId, string TypeNameEn, string TypeNameAr, decimal Amount, DateOnly ExpenseDate, string? Description,
    Guid ReceiptFileId, string Status, Guid? DecidedBy, DateTimeOffset? DecidedAt, string? RejectReason, DateTimeOffset CreatedAt);
public sealed record ExpenseQuery(string? Status, Guid? RepId, DateOnly? From, DateOnly? To, int Skip, int Take);
public sealed record ExpensePage(IReadOnlyList<ExpenseView> Items, int Total, decimal TotalAmount);
public sealed record DecideExpenseRequest(bool Approve, string? Reason);
public enum ExpenseOutcome { Ok, NotFound, NotSubmitted, ReceiptProblem }

public interface IExpenseStore
{
    Task<bool> ExpenseTypeActiveAsync(Guid id, CancellationToken ct = default);
    /// <summary>The receipt must be a stored file that exists and is not attached to another claim.</summary>
    Task<bool> ReceiptUsableAsync(Guid fileId, CancellationToken ct = default);
    /// <summary>Saves the claim; a repeat of the same client id returns the stored claim. Null when the receipt is already used by another claim.</summary>
    Task<Guid?> CreateAsync(Guid repId, ExpenseInput i, AuditRecord audit, CancellationToken ct = default);
    Task<ExpenseView?> GetAsync(Guid id, CancellationToken ct = default);
    Task<ExpensePage> ListAsync(ExpenseQuery q, TargetFilter f, CancellationToken ct = default);
    Task<ExpenseOutcome> DecideAsync(Guid id, bool approve, Guid by, string? reason, AuditRecord audit, CancellationToken ct = default);
    Task<IReadOnlyList<Guid>> RepAreasAsync(Guid repId, CancellationToken ct = default);
}
