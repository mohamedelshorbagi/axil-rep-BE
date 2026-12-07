namespace AxilRep.Application.Plans;

/// <summary>A place a rep can visit, with its map position.</summary>
public sealed record PlanPoint(Guid Id, bool IsDoctor, double Latitude, double Longitude);

/// <summary>Road distances in metres between points, row = from, column = to. Source says where they came from ("google" or "straight_line_estimate").</summary>
public sealed record RoadMatrix(double?[][] Metres, string Source);

/// <summary>Road distances for a list of (latitude, longitude) pairs. Null (or an exception) means "not available": the plan then falls back to an estimate from straight-line distance.</summary>
public interface IRoadDistanceProvider
{
    Task<RoadMatrix?> GetMatrixAsync(IReadOnlyList<(double Latitude, double Longitude)> points, CancellationToken ct = default);
}

public sealed class NoRoadDistanceProvider : IRoadDistanceProvider
{
    public Task<RoadMatrix?> GetMatrixAsync(IReadOnlyList<(double Latitude, double Longitude)> points, CancellationToken ct = default) => Task.FromResult<RoadMatrix?>(null);
}

public interface IPlanPointStore
{
    /// <summary>Map positions of the rep's assigned doctors (and linked pharmacies when asked). Places without a position are not returned.</summary>
    Task<IReadOnlyList<PlanPoint>> PointsAsync(Guid repId, bool includePharmacies, CancellationToken ct = default);
}

/// <summary>What the rep asks for: how many visits a day, which weekdays (ISO 1=Monday..7=Sunday) are field days, which doctors, whether pharmacies are included, the first visit time and the minutes per visit.</summary>
public sealed record GenerateOptionsRequest(int? PerDay, IReadOnlyList<int>? WorkDays, IReadOnlyList<Guid>? DoctorIds, bool IncludePharmacies, string? StartTime, int? SlotMinutes);

public sealed record SkippedPlace(Guid? DoctorId, Guid? PharmacyId, string Name, string Reason);

public sealed record GeneratedOption(string Code, string Name, long TotalMetres, IReadOnlyList<long> DayMetres, int OutsideHours, PlanContent Content);

/// <summary>Plan options for one week, shortest road distance first. Each option's Content can be saved as the plan as it is.</summary>
public sealed record GeneratedOptions(DateOnly WeekStart, string DistanceSource, IReadOnlyList<GeneratedOption> Options, IReadOnlyList<SkippedPlace> Skipped);

public sealed record PlanWeekView(DateOnly WeekStart, PlanView? Plan);
public sealed record PlanOverview(IReadOnlyList<PlanWeekView> Weeks);

public sealed record CopyWeekResult(PlanView Plan, IReadOnlyList<string> Skipped);
