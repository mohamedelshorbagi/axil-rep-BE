using AxilRep.Application.Admin;

namespace AxilRep.Application.District;

/// <summary>Who calls a district manager screen. Global callers (admin) see every medical rep; others see the reps below them in the manager tree.</summary>
public sealed record DistrictCaller(Guid UserId, bool Global);

public sealed record TeamRep(Guid Id, string Name, DateTimeOffset? LastSync);

// ---- sample allocation
public sealed record SampleProduct(Guid Id, string Code, string Name);
public sealed record AllocationRep(Guid RepId, string RepName, IReadOnlyDictionary<Guid, int> Units);
public sealed record AllocationBatch(Guid ProductId, string Batch, DateOnly Expiry, int Available);
public sealed record Allocation(string Month, IReadOnlyList<SampleProduct> Products, IReadOnlyList<AllocationRep> Reps, IReadOnlyList<AllocationBatch> Batches);
public sealed record AllocationRow(Guid RepId, Guid ProductId, int Units);
public sealed record SaveAllocationRequest(string? Month, IReadOnlyList<AllocationRow>? Rows);
public sealed record AllocationCell(Guid RepId, Guid ProductId, int Units);

// ---- sample requests and report
public sealed record SampleRequestView(Guid Id, Guid RepId, string RepName, Guid ProductId, string ProductName, int Units, string? Reason, int LeftInBag, string Status,
    DateTimeOffset? DecidedAt, string? RejectReason);
public sealed record SampleRequestPage(IReadOnlyList<SampleRequestView> Items, int Total);
public sealed record DecideSampleRequest(bool Approve, string? Reason);
public enum DecideOutcome { Ok, NotFound, AlreadyDecided }
public sealed record ReportProduct(Guid ProductId, string Name, int Units);
public sealed record ReportRep(Guid RepId, string RepName, int Units, int Doctors, int SignedPct);
public sealed record SamplesReport(DateOnly From, DateOnly To, IReadOnlyList<ReportProduct> ByProduct, IReadOnlyList<ReportRep> ByRep);

// ---- pharmacies
public sealed record PharmacyArea(Guid Id, string Name, string Governorate);
public sealed record LinkedPharmacy(Guid Id, string SystemCode, string Name, string? AreaName, string? Governorate, string? Address, string? AddedBy, string? Phone,
    bool AppRegistered, IReadOnlyList<string> Doctors, decimal? LastMonthSales);
public sealed record LinkedPharmacyPage(IReadOnlyList<LinkedPharmacy> Items, int Total);
public sealed record NewPharmacy(string? Name, Guid? AreaId, string? Address, string? Phone);
public enum AddPharmacyOutcome { Ok, UnknownArea }

// ---- dashboard (shapes of the web app's district.api.ts)
public sealed record DashboardRep(Guid RepId, string RepName, int Planned, int Done, int Doctors, int Covered, int OffSchedule, int Samples, DateTimeOffset? LastSync);
public sealed record AdherenceFigure(int Done, int Planned, int? PreviousPct);
public sealed record CoverageFigure(int Covered, int Total, int? PreviousPct);
public sealed record OffScheduleFigure(int Count, int? Previous);
public sealed record SamplesGivenFigure(int Units, int Products, int PendingRequests);
public sealed record DayFigure(DateOnly Day, int Planned, int Done);
public sealed record ClassCoverage(string ClassCode, int Covered, int Total);
public sealed record SalesLine(string Name, decimal Actual, decimal Target);
public sealed record SalesFigure(int ElapsedDays, int PeriodDays, IReadOnlyList<SalesLine> Lines);
public sealed record Trends(IReadOnlyList<int> Adherence, IReadOnlyList<int> Coverage, IReadOnlyList<int> OffSchedule, IReadOnlyList<int> Samples, IReadOnlyList<decimal> Sales);
public sealed record WeekPlanRow(Guid RepId, string RepName, string Status, int? Visits);
public sealed record WeekPlans(int Week, DateOnly? DueDate, IReadOnlyList<WeekPlanRow> Rows);
public sealed record WaitingItem(string Kind, string RepName, string Text, string Link);
public sealed record DistrictDashboard(string Month, int RepCount, int DoctorCount, AdherenceFigure Adherence, CoverageFigure Coverage, OffScheduleFigure OffSchedule,
    SamplesGivenFigure SamplesGiven, IReadOnlyList<DayFigure> VisitsPerDay, IReadOnlyList<ClassCoverage> CoverageByClass, SalesFigure Sales, Trends Trends,
    WeekPlans WeekPlans, IReadOnlyList<WaitingItem> Waiting, IReadOnlyList<DashboardRep> Reps);

/// <summary>One rep's figures for a period: planned visits due by <c>through</c> and how many of them were made, assigned doctors and how many were visited, unplanned visits and sample units handed out.</summary>
public sealed record RepPeriod(Guid RepId, int Planned, int Done, int Doctors, int Covered, int OffSchedule, int Samples);
public sealed record PlanState(Guid RepId, string Status, int Visits);

public interface IDistrictStore
{
    Task<string> LocaleAsync(Guid userId, CancellationToken ct = default);
    Task<string> TimeZoneAsync(CancellationToken ct = default);
    /// <summary>Active medical reps: all of them when global, otherwise those below the manager in the manager tree.</summary>
    Task<IReadOnlyList<TeamRep>> TeamAsync(Guid managerId, bool global, CancellationToken ct = default);

    // sample allocation
    Task<IReadOnlyList<SampleProduct>> SampleProductsAsync(bool arabic, CancellationToken ct = default);
    Task<IReadOnlyList<AllocationCell>> AllocationsAsync(DateOnly month, Guid[] reps, CancellationToken ct = default);
    Task<IReadOnlyList<AllocationBatch>> BatchesAsync(CancellationToken ct = default);
    Task<int> CountActiveProductsAsync(Guid[] ids, CancellationToken ct = default);
    Task SaveAllocationsAsync(DateOnly month, IReadOnlyList<AllocationRow> rows, Guid by, AuditRecord audit, CancellationToken ct = default);

    // sample requests and report
    Task<SampleRequestPage> SampleRequestsAsync(Guid[] reps, string? status, int skip, int take, bool arabic, CancellationToken ct = default);
    Task<SampleRequestView?> SampleRequestAsync(Guid id, bool arabic, CancellationToken ct = default);
    /// <summary>Decides a pending request; an approval adds the units to the rep's bag by an allocation movement in the same transaction.</summary>
    Task<DecideOutcome> DecideSampleRequestAsync(Guid id, bool approve, string? reason, Guid by, AuditRecord audit, CancellationToken ct = default);
    Task<SamplesReport> SamplesReportAsync(Guid[] reps, DateOnly from, DateOnly to, bool arabic, CancellationToken ct = default);

    // pharmacies
    Task<IReadOnlyList<PharmacyArea>> AreasAsync(bool arabic, CancellationToken ct = default);
    /// <summary>Pharmacies linked to the reps' doctors or added by the caller or the reps; every pharmacy when <paramref name="reps"/> is null.</summary>
    Task<LinkedPharmacyPage> LinkedAsync(Guid[]? reps, Guid caller, string? search, int skip, int take, bool arabic, CancellationToken ct = default);
    Task<LinkedPharmacy?> PharmacyAsync(Guid id, bool arabic, CancellationToken ct = default);
    Task<(AddPharmacyOutcome Outcome, Guid Id)> AddPharmacyAsync(NewPharmacy p, Guid by, AuditRecord audit, CancellationToken ct = default);

    // dashboard
    Task<IReadOnlyList<RepPeriod>> RepPeriodAsync(Guid[] reps, DateOnly from, DateOnly to, DateOnly through, CancellationToken ct = default);
    Task<int> ProductsGivenAsync(Guid[] reps, DateOnly from, DateOnly to, CancellationToken ct = default);
    Task<int> PendingSampleRequestsAsync(Guid[] reps, CancellationToken ct = default);
    Task<IReadOnlyList<DayFigure>> VisitsPerDayAsync(Guid[] reps, DateOnly from, DateOnly through, CancellationToken ct = default);
    Task<IReadOnlyList<ClassCoverage>> CoverageByClassAsync(Guid[] reps, DateOnly from, DateOnly to, CancellationToken ct = default);
    /// <summary>Delivered sales per active product line of the pharmacies linked to the reps (each pharmacy once), with the reps' line targets for periods overlapping the range.</summary>
    Task<IReadOnlyList<SalesLine>> LineSalesAsync(Guid[] reps, DateOnly from, DateOnly to, bool arabic, CancellationToken ct = default);
    Task<decimal> SalesAsync(Guid[] reps, DateOnly from, DateOnly to, CancellationToken ct = default);
    Task<int> WeekStartDayAsync(CancellationToken ct = default);
    Task<IReadOnlyList<PlanState>> WeekPlansAsync(Guid[] reps, DateOnly weekStart, CancellationToken ct = default);
    Task<IReadOnlyList<WaitingItem>> WaitingAsync(Guid manager, Guid[] reps, bool arabic, int take, CancellationToken ct = default);
}
