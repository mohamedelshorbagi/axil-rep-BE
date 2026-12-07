namespace AxilRep.Application.Reports;

public sealed record ReportCaller(Guid UserId, bool CanView, IReadOnlyList<string> Scopes);
/// <summary>A report as a table, so the screen and the CSV export read the same thing.</summary>
public sealed record ReportTable(string Title, IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<object?>> Rows);
public sealed record ReportScope(IReadOnlyList<Guid>? Areas);

public sealed record SalesRow(string Key, string Label, int Orders, long Units, decimal Amount);
public sealed record VisitRow(Guid RepId, string RepName, int Visits, int Completed, int OutsideZone, int Mocked);
public sealed record FlaggedRow(string Source, string RepName, DateTimeOffset At, bool WithinZone, bool Mock, decimal? DistanceM, string? Reason);
public sealed record NotVisitedRow(string Code, string Name, string? Area, DateTimeOffset? LastVisit);
public sealed record StockRow(string ProductCode, string ProductName, string BatchNo, DateOnly Expiry, int Units);

public interface IReportStore
{
    Task<IReadOnlyList<SalesRow>> SalesAsync(DateTimeOffset from, DateTimeOffset to, string groupBy, ReportScope s, CancellationToken ct = default);
    Task<IReadOnlyList<VisitRow>> VisitsAsync(DateTimeOffset from, DateTimeOffset to, ReportScope s, CancellationToken ct = default);
    Task<IReadOnlyList<FlaggedRow>> FlaggedAsync(DateTimeOffset from, DateTimeOffset to, ReportScope s, CancellationToken ct = default);
    Task<IReadOnlyList<NotVisitedRow>> NotVisitedAsync(string type, DateTimeOffset before, ReportScope s, CancellationToken ct = default);
    Task<IReadOnlyList<StockRow>> StockAsync(DateOnly? expiringBefore, CancellationToken ct = default);
}
