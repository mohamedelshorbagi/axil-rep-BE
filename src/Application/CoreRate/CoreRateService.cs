using System.Text.Json;
using AxilRep.Application.Admin;
using AxilRep.Application.Print;
using AxilRep.Application.Reports;

namespace AxilRep.Application.CoreRate;

public sealed record CoreRatePerson(Guid UserId, string Name, string Role, Guid? ManagerId);
public sealed record CoreRateEmployee(Guid UserId, string Name, string Role, bool CanSetTarget);
/// <summary>Achievement is null when the target is zero; the average is null when the period has no day with a target.</summary>
public sealed record CoreRateRow(Guid UserId, string Name, string Role, int Actual, int Target, int WorkingDays, decimal? AveragePerWorkingDay, int? Achievement, bool CanSetTarget);
public sealed record CoreRateReport(string Period, DateOnly From, DateOnly To, IReadOnlyList<CoreRateRow> Rows);
public sealed record DayCount(Guid UserId, DateOnly Day, int Visits);
public sealed record DefaultTarget(Guid UserId, DateOnly EffectiveFrom, int VisitsPerDay);
public sealed record OffDay(Guid UserId, DateOnly Day);
public sealed record DayTarget(DateOnly Day, int Target, bool Override);
public sealed record CoreRateTargets(IReadOnlyList<DefaultTarget> Defaults, IReadOnlyList<DayTarget> Days);
public sealed record DefaultTargetRequest(DateOnly EffectiveFrom, int VisitsPerDay);
public sealed record DayTargetRequest(int Visits);

public interface ICoreRateStore
{
    Task<bool> IsAdminAsync(Guid userId, CancellationToken ct = default);
    /// <summary>Reps and field managers who are the viewer or anywhere below them; everyone when <paramref name="all"/>.</summary>
    Task<IReadOnlyList<CoreRatePerson>> ScopeAsync(Guid viewer, bool all, CancellationToken ct = default);
    Task<DateOnly> TodayAsync(CancellationToken ct = default);
    /// <summary>ISO day, 1 Monday to 7 Sunday.</summary>
    Task<int> WeekStartDayAsync(CancellationToken ct = default);
    Task<string> LocaleAsync(Guid userId, CancellationToken ct = default);
    /// <summary>Completed doctor visits per person and day; a visit counts once for its owner and for each participant.</summary>
    Task<IReadOnlyList<DayCount>> VisitsAsync(Guid[] users, DateOnly from, DateOnly to, CancellationToken ct = default);
    Task<IReadOnlyList<DefaultTarget>> DefaultsAsync(Guid[] users, CancellationToken ct = default);
    Task<IReadOnlyList<DayCount>> OverridesAsync(Guid[] users, DateOnly from, DateOnly to, CancellationToken ct = default);
    /// <summary>Days planned as other than field work on a sent or approved plan.</summary>
    Task<IReadOnlyList<OffDay>> OffDaysAsync(Guid[] users, DateOnly from, DateOnly to, CancellationToken ct = default);
    Task SetDefaultAsync(Guid userId, DateOnly effectiveFrom, int visits, Guid by, AuditRecord audit, CancellationToken ct = default);
    /// <summary>Null removes the override.</summary>
    Task SetDayAsync(Guid userId, DateOnly day, int? visits, Guid by, AuditRecord audit, CancellationToken ct = default);
}

/// <summary>Core Rate: completed doctor visits against the daily target, over a day, a company week or a month.</summary>
public sealed class CoreRateService(ICoreRateStore store)
{
    public static readonly string[] Periods = ["day", "week", "month"];
    public const int MaxTargetDays = 92;
    private static AdminResult<T> Fail<T>(AdminError e, string m) => AdminResult<T>.Fail(e, m);
    private static string Json(object o) => JsonSerializer.Serialize(o, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private async Task<(IReadOnlyList<CoreRatePerson> People, bool Admin)> ScopeAsync(Guid viewer, CancellationToken ct)
    {
        var admin = await store.IsAdminAsync(viewer, ct);
        return (await store.ScopeAsync(viewer, admin, ct), admin);
    }

    private static bool CanSet(CoreRatePerson p, Guid viewer, bool admin) => admin || p.ManagerId == viewer;

    public async Task<AdminResult<IReadOnlyList<CoreRateEmployee>>> EmployeesAsync(Guid viewer, CancellationToken ct = default)
    {
        var (people, admin) = await ScopeAsync(viewer, ct);
        return AdminResult<IReadOnlyList<CoreRateEmployee>>.Ok(people.Select(p => new CoreRateEmployee(p.UserId, p.Name, p.Role, CanSet(p, viewer, admin))).ToList());
    }

    private async Task<DateOnly[]> PeriodAsync(string period, DateOnly date, CancellationToken ct)
    {
        if (period == "day") return [date, date];
        if (period == "month") { var first = new DateOnly(date.Year, date.Month, 1); return [first, first.AddMonths(1).AddDays(-1)]; }
        var start = await store.WeekStartDayAsync(ct);
        var iso = date.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)date.DayOfWeek;
        var from = date.AddDays(-((iso - start + 7) % 7));
        return [from, from.AddDays(6)];
    }

    /// <summary>The override; else 0 on a day planned as other than field work; else the latest default that has started; else 0.</summary>
    private async Task<Func<Guid, DateOnly, (int Target, bool Override)>> TargetsAsync(Guid[] users, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var overrides = (await store.OverridesAsync(users, from, to, ct)).ToDictionary(o => (o.UserId, o.Day), o => o.Visits);
        var off = (await store.OffDaysAsync(users, from, to, ct)).Select(o => (o.UserId, o.Day)).ToHashSet();
        var defaults = (await store.DefaultsAsync(users, ct)).ToLookup(d => d.UserId);
        return (user, day) =>
        {
            if (overrides.TryGetValue((user, day), out var v)) return (v, true);
            if (off.Contains((user, day))) return (0, false);
            var d = defaults[user].Where(x => x.EffectiveFrom <= day).OrderByDescending(x => x.EffectiveFrom).FirstOrDefault();
            return (d?.VisitsPerDay ?? 0, false);
        };
    }

    public async Task<AdminResult<CoreRateReport>> ReportAsync(string? period, DateOnly? date, Guid? userId, Guid viewer, CancellationToken ct = default)
    {
        var p = (period ?? "day").ToLowerInvariant();
        if (!Periods.Contains(p)) return Fail<CoreRateReport>(AdminError.Invalid, "The period is day, week or month.");
        var (people, admin) = await ScopeAsync(viewer, ct);
        if (userId is { } one) people = people.Where(x => x.UserId == one).ToList();
        if (people.Count == 0) return Fail<CoreRateReport>(AdminError.Forbidden, "No access to this employee.");
        var range = await PeriodAsync(p, date ?? await store.TodayAsync(ct), ct);
        var (from, to) = (range[0], range[1]);
        var users = people.Select(x => x.UserId).ToArray();
        var target = await TargetsAsync(users, from, to, ct);
        var visits = (await store.VisitsAsync(users, from, to, ct)).ToLookup(v => v.UserId);
        var days = Enumerable.Range(0, to.DayNumber - from.DayNumber + 1).Select(from.AddDays).ToList();
        var rows = people.Select(x =>
        {
            var actual = visits[x.UserId].Sum(v => v.Visits);
            var targets = days.Select(d => target(x.UserId, d).Target).ToList();
            var total = targets.Sum();
            var working = targets.Count(t => t > 0);
            return new CoreRateRow(x.UserId, x.Name, x.Role, actual, total, working,
                working > 0 ? Math.Round((decimal)actual / working, 1, MidpointRounding.AwayFromZero) : null,
                total > 0 ? (int)Math.Round(actual * 100m / total, MidpointRounding.AwayFromZero) : null, CanSet(x, viewer, admin));
        }).ToList();
        return AdminResult<CoreRateReport>.Ok(new(p, from, to, rows));
    }

    /// <summary>The report as a table for the Excel and print exports, in the reader's language.</summary>
    public static ReportTable Table(CoreRateReport r, string lang)
    {
        var period = r.From == r.To ? r.From.ToString("yyyy-MM-dd") : $"{r.From:yyyy-MM-dd} – {r.To:yyyy-MM-dd}";
        return new ReportTable($"{PrintDocuments.Label("core_rate", lang)} {period}",
            ["name", "role", "visits", "target", "working_days", "avg_per_day", "achievement_pct"],
            r.Rows.Select(x => (IReadOnlyList<object?>)[x.Name, PrintDocuments.Label(x.Role, lang), x.Actual, x.Target, x.WorkingDays,
                (object?)x.AveragePerWorkingDay ?? "—", (object?)x.Achievement ?? "—"]).ToList());
    }

    public Task<string> LanguageAsync(string? lang, Guid viewer, CancellationToken ct = default) =>
        lang is "en" or "ar" ? Task.FromResult(lang) : store.LocaleAsync(viewer, ct);

    public async Task<AdminResult<CoreRateTargets>> TargetsOfAsync(Guid userId, DateOnly from, DateOnly to, Guid viewer, CancellationToken ct = default)
    {
        var (people, _) = await ScopeAsync(viewer, ct);
        if (people.All(x => x.UserId != userId)) return Fail<CoreRateTargets>(AdminError.Forbidden, "No access to this employee.");
        if (to < from || to.DayNumber - from.DayNumber >= MaxTargetDays) return Fail<CoreRateTargets>(AdminError.Invalid, $"Ask for up to {MaxTargetDays} days.");
        var target = await TargetsAsync([userId], from, to, ct);
        var days = Enumerable.Range(0, to.DayNumber - from.DayNumber + 1).Select(from.AddDays)
            .Select(d => { var (v, o) = target(userId, d); return new DayTarget(d, v, o); }).ToList();
        return AdminResult<CoreRateTargets>.Ok(new((await store.DefaultsAsync([userId], ct)).OrderBy(d => d.EffectiveFrom).ToList(), days));
    }

    private async Task<AdminResult<bool>?> RefuseSetAsync(Guid userId, int? visits, Guid viewer, CancellationToken ct)
    {
        var (people, admin) = await ScopeAsync(viewer, ct);
        var person = people.FirstOrDefault(x => x.UserId == userId);
        if (person is null || !CanSet(person, viewer, admin)) return Fail<bool>(AdminError.Forbidden, "Only the direct manager or an admin sets this target.");
        return visits < 0 ? Fail<bool>(AdminError.Invalid, "A target cannot be negative.") : null;
    }

    public async Task<AdminResult<bool>> SetDefaultAsync(Guid userId, DefaultTargetRequest r, Guid viewer, string? ip, CancellationToken ct = default)
    {
        if (await RefuseSetAsync(userId, r.VisitsPerDay, viewer, ct) is { } no) return no;
        if (r.EffectiveFrom == default) return Fail<bool>(AdminError.Invalid, "Give the date the target starts.");
        await store.SetDefaultAsync(userId, r.EffectiveFrom, r.VisitsPerDay, viewer,
            new AuditRecord(viewer, "core_rate.default", "app_user", userId.ToString(), AfterJson: Json(r), Ip: ip), ct);
        return AdminResult<bool>.Ok(true);
    }

    public async Task<AdminResult<bool>> SetDayAsync(Guid userId, DateOnly day, int? visits, Guid viewer, string? ip, CancellationToken ct = default)
    {
        if (await RefuseSetAsync(userId, visits, viewer, ct) is { } no) return no;
        await store.SetDayAsync(userId, day, visits, viewer,
            new AuditRecord(viewer, "core_rate.day", "app_user", userId.ToString(), AfterJson: Json(new { day, visits }), Ip: ip), ct);
        return AdminResult<bool>.Ok(true);
    }
}
