using AxilRep.Application.Admin;
using AxilRep.Application.CoreRate;
using AxilRep.Application.District;
using AxilRep.Application.Print;
using AxilRep.Application.Reports;

namespace AxilRep.Application.Frequency;

/// <summary>One person's part in one completed doctor visit. Type is the number of people on it.</summary>
public sealed record VisitCredit(Guid VisitId, Guid DoctorId, string DoctorName, Guid UserId, int Type);
public sealed record EmployeeVisits(Guid UserId, string Name, int Visits);
public sealed record DoctorFrequency(Guid DoctorId, string Name, int Visits, int Single, int Double, int Triple, IReadOnlyList<EmployeeVisits> ByEmployee);
public sealed record FrequencyReport(string Month, IReadOnlyList<DoctorFrequency> Doctors);

public interface IFrequencyStore
{
    /// <summary>The completed doctor visits of these people in the range, as owner or participant; only their own parts are returned.</summary>
    Task<IReadOnlyList<VisitCredit>> CreditsAsync(Guid[] users, DateOnly from, DateOnly to, CancellationToken ct = default);
}

/// <summary>Visits per doctor in a calendar month, limited to the viewer's part of the reporting tree. A visit counts once however many went.</summary>
public sealed class FrequencyService(ICoreRateStore people, IFrequencyStore store)
{
    public async Task<AdminResult<FrequencyReport>> ReportAsync(string? month, Guid? userId, Guid viewer, CancellationToken ct = default)
    {
        DateOnly first;
        if (month is null) { var today = await people.TodayAsync(ct); first = new(today.Year, today.Month, 1); }
        else if (TeamSampleService.ParseMonth(month) is { } m) first = m;
        else return AdminResult<FrequencyReport>.Fail(AdminError.Invalid, "Give the month as YYYY-MM.");

        var scope = await people.ScopeAsync(viewer, await people.IsAdminAsync(viewer, ct), ct);
        if (userId is { } one) scope = scope.Where(p => p.UserId == one).ToList();
        if (scope.Count == 0) return AdminResult<FrequencyReport>.Fail(AdminError.Forbidden, "No access to this employee.");
        var names = scope.ToDictionary(p => p.UserId, p => p.Name);
        var credits = await store.CreditsAsync([.. names.Keys], first, first.AddMonths(1).AddDays(-1), ct);

        var doctors = credits.GroupBy(c => (c.DoctorId, c.DoctorName)).Select(g =>
        {
            var visits = g.DistinctBy(c => c.VisitId).ToList();
            var by = g.GroupBy(c => c.UserId).Select(e => new EmployeeVisits(e.Key, names[e.Key], e.Select(c => c.VisitId).Distinct().Count()))
                .OrderByDescending(e => e.Visits).ThenBy(e => e.Name).ToList();
            return new DoctorFrequency(g.Key.DoctorId, g.Key.DoctorName, visits.Count,
                visits.Count(v => v.Type <= 1), visits.Count(v => v.Type == 2), visits.Count(v => v.Type >= 3), by);
        }).OrderByDescending(d => d.Visits).ThenBy(d => d.Name).ToList();
        return AdminResult<FrequencyReport>.Ok(new(first.ToString("yyyy-MM"), doctors));
    }

    /// <summary>The report as a table for the Excel and print exports, in the reader's language.</summary>
    public static ReportTable Table(FrequencyReport r, string lang) => new($"{PrintDocuments.Label("frequency", lang)} {r.Month}",
        ["doctor", "visits", "single", "double", "triple", "by_employee"],
        r.Doctors.Select(d => (IReadOnlyList<object?>)[d.Name, d.Visits, d.Single, d.Double, d.Triple, string.Join(lang == "ar" ? "، " : ", ", d.ByEmployee.Select(e => $"{e.Name} ({e.Visits})"))]).ToList());
}
