using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AxilRep.Application.Admin;

namespace AxilRep.Application.District;

/// <summary>
/// The district manager's dashboard and the pharmacies linked to their team. A manager sees the reps below them in the manager tree (an admin sees every
/// medical rep). Days are company days (setting <c>locale.time_zone</c>). Visits planned in approved plans count once their day has come; a visit with no
/// planned item is off schedule. Sales are delivered order lines of the pharmacies linked to the team's doctors, each pharmacy counted once.
/// </summary>
public sealed partial class DistrictService(IDistrictStore store, TimeProvider clock)
{
    public const int MaxName = 120, MaxAddress = 200, TrendMonths = 6, WaitingTake = 20;
    private static AdminResult<T> Fail<T>(AdminError e, string m) => AdminResult<T>.Fail(e, m);
    private static string Json(object o) => JsonSerializer.Serialize(o, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    [GeneratedRegex("^[0-9+ -]{7,20}$")] private static partial Regex PhonePattern();

    /// <summary>Whole-number percentage, rounded half away from zero, or null when there is nothing to divide by.</summary>
    public static int? Pct(int part, int whole) => whole > 0 ? (int)Math.Round(part * 100m / whole, MidpointRounding.AwayFromZero) : null;
    private static int IsoDay(DateOnly d) => d.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)d.DayOfWeek;
    private static DateOnly MonthEnd(DateOnly first) => first.AddMonths(1).AddDays(-1);
    private static DateOnly Min(DateOnly a, DateOnly b) => a < b ? a : b;
    private async Task<bool> ArabicAsync(DistrictCaller who, CancellationToken ct) => await store.LocaleAsync(who.UserId, ct) == "ar";

    /// <summary>Today in the company's time zone (UTC when the zone name is unknown).</summary>
    public async Task<DateOnly> TodayAsync(CancellationToken ct = default)
    {
        var now = clock.GetUtcNow();
        var zone = TimeZoneInfo.TryFindSystemTimeZoneById(await store.TimeZoneAsync(ct), out var tz) ? tz : TimeZoneInfo.Utc;
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
    }

    public async Task<AdminResult<DistrictDashboard>> DashboardAsync(string? month, DistrictCaller who, CancellationToken ct = default)
    {
        if (TeamSampleService.ParseMonth(month) is not { } ms) return Fail<DistrictDashboard>(AdminError.Invalid, "Give the month as YYYY-MM.");
        var today = await TodayAsync(ct);
        var arabic = await ArabicAsync(who, ct);
        var team = await store.TeamAsync(who.UserId, who.Global, ct);
        var reps = team.Select(r => r.Id).ToArray();

        async Task<IReadOnlyList<RepPeriod>> PeriodAsync(DateOnly first) =>
            await store.RepPeriodAsync(reps, first, MonthEnd(first), Min(MonthEnd(first), today), ct);
        DateOnly Through(DateOnly first) => Min(MonthEnd(first), today);

        var months = Enumerable.Range(0, TrendMonths).Select(i => ms.AddMonths(i - (TrendMonths - 1))).ToList(); // oldest first, the month last
        var periods = new List<IReadOnlyList<RepPeriod>>();
        var sales = new List<decimal>();
        foreach (var m in months)
        {
            periods.Add(await PeriodAsync(m));
            sales.Add(await store.SalesAsync(reps, m, MonthEnd(m), ct));
        }
        var cur = periods[^1]; var prev = periods[^2];
        static int Sum(IReadOnlyList<RepPeriod> p, Func<RepPeriod, int> f) => p.Sum(f);

        var adherence = new AdherenceFigure(Sum(cur, p => p.Done), Sum(cur, p => p.Planned), Pct(Sum(prev, p => p.Done), Sum(prev, p => p.Planned)));
        var coverage = new CoverageFigure(Sum(cur, p => p.Covered), Sum(cur, p => p.Doctors), Pct(Sum(prev, p => p.Covered), Sum(prev, p => p.Doctors)));
        var off = new OffScheduleFigure(Sum(cur, p => p.OffSchedule), Sum(prev, p => p.OffSchedule));
        var samples = new SamplesGivenFigure(Sum(cur, p => p.Samples), await store.ProductsGivenAsync(reps, ms, MonthEnd(ms), ct), await store.PendingSampleRequestsAsync(reps, ct));

        var through = Through(ms);
        var perDay = (await store.VisitsPerDayAsync(reps, ms, through, ct)).ToDictionary(d => d.Day);
        var days = new List<DayFigure>();
        for (var d = ms; d <= through; d = d.AddDays(1)) days.Add(perDay.TryGetValue(d, out var f) ? f : new DayFigure(d, 0, 0));

        var qs = new DateOnly(ms.Year, (ms.Month - 1) / 3 * 3 + 1, 1); var qe = qs.AddMonths(3).AddDays(-1);
        var periodDays = qe.DayNumber - qs.DayNumber + 1;
        var elapsed = Math.Clamp(Min(today, qe).DayNumber - qs.DayNumber + 1, 0, periodDays);
        var salesFigure = new SalesFigure(elapsed, periodDays, await store.LineSalesAsync(reps, qs, qe, arabic, ct));

        var trends = new Trends(
            periods.Select(p => Pct(Sum(p, x => x.Done), Sum(p, x => x.Planned)) ?? 0).ToList(),
            periods.Select(p => Pct(Sum(p, x => x.Covered), Sum(p, x => x.Doctors)) ?? 0).ToList(),
            periods.Select(p => Sum(p, x => x.OffSchedule)).ToList(),
            periods.Select(p => Sum(p, x => x.Samples)).ToList(),
            sales);

        // the plans of the coming week
        var startDay = await store.WeekStartDayAsync(ct);
        var nextWeek = today.AddDays(-((IsoDay(today) - startDay + 7) % 7)).AddDays(7);
        var states = (await store.WeekPlansAsync(reps, nextWeek, ct)).ToDictionary(s => s.RepId);
        var weekRows = team.Select(r => states.TryGetValue(r.Id, out var s)
            ? new WeekPlanRow(r.Id, r.Name, s.Status switch { "approved" => "approved", "submitted" => "waiting", "rejected" => "sent_back", _ => "not_sent" }, s.Visits)
            : new WeekPlanRow(r.Id, r.Name, "not_sent", null)).ToList();
        var week = new WeekPlans(ISOWeek.GetWeekOfYear(nextWeek.AddDays(3).ToDateTime(TimeOnly.MinValue)), null, weekRows);

        var byRep = cur.ToDictionary(p => p.RepId);
        var repRows = team.Select(r => byRep.TryGetValue(r.Id, out var p)
            ? new DashboardRep(r.Id, r.Name, p.Planned, p.Done, p.Doctors, p.Covered, p.OffSchedule, p.Samples, r.LastSync)
            : new DashboardRep(r.Id, r.Name, 0, 0, 0, 0, 0, 0, r.LastSync)).ToList();

        return AdminResult<DistrictDashboard>.Ok(new DistrictDashboard(ms.ToString("yyyy-MM", CultureInfo.InvariantCulture), team.Count, coverage.Total, adherence, coverage, off, samples,
            days, await store.CoverageByClassAsync(reps, ms, MonthEnd(ms), ct), salesFigure, trends, week,
            await store.WaitingAsync(who.UserId, reps, arabic, WaitingTake, ct), repRows));
    }

    // ---- pharmacies -------------------------------------------------------------------------------------------------------------------

    public async Task<AdminResult<IReadOnlyList<PharmacyArea>>> AreasAsync(DistrictCaller who, CancellationToken ct = default) =>
        AdminResult<IReadOnlyList<PharmacyArea>>.Ok(await store.AreasAsync(await ArabicAsync(who, ct), ct));

    public async Task<AdminResult<LinkedPharmacyPage>> LinkedAsync(string? search, int skip, int take, DistrictCaller who, CancellationToken ct = default)
    {
        var s = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        if (s?.Length > 100) return Fail<LinkedPharmacyPage>(AdminError.Invalid, "The search is limited to 100 characters.");
        Guid[]? reps = who.Global ? null : (await store.TeamAsync(who.UserId, false, ct)).Select(r => r.Id).ToArray();
        return AdminResult<LinkedPharmacyPage>.Ok(await store.LinkedAsync(reps, who.UserId, s, Math.Max(0, skip), Math.Clamp(take, 1, 100), await ArabicAsync(who, ct), ct));
    }

    /// <summary>The manager records a pharmacy near their doctors. It gets the next system code and shows in their list as added by them.</summary>
    public async Task<AdminResult<LinkedPharmacy>> AddPharmacyAsync(NewPharmacy p, DistrictCaller who, string? ip, CancellationToken ct = default)
    {
        var name = p.Name?.Trim() ?? ""; var address = p.Address?.Trim() ?? "";
        var phone = string.IsNullOrWhiteSpace(p.Phone) ? null : p.Phone.Trim();
        if (name.Length is 0 or > MaxName) return Fail<LinkedPharmacy>(AdminError.Invalid, $"The name is required, up to {MaxName} characters.");
        if (p.AreaId is not { } area) return Fail<LinkedPharmacy>(AdminError.Invalid, "Choose an area.");
        if (address.Length is 0 or > MaxAddress) return Fail<LinkedPharmacy>(AdminError.Invalid, $"The address is required, up to {MaxAddress} characters.");
        if (phone is not null && !PhonePattern().IsMatch(phone)) return Fail<LinkedPharmacy>(AdminError.Invalid, "The phone has 7 to 20 digits, spaces, + or -.");
        var clean = new NewPharmacy(name, area, address, phone);
        var (outcome, id) = await store.AddPharmacyAsync(clean, who.UserId, new AuditRecord(who.UserId, "pharmacy.add_nearby", "pharmacy", null, AfterJson: Json(clean), Ip: ip), ct);
        if (outcome == AddPharmacyOutcome.UnknownArea) return Fail<LinkedPharmacy>(AdminError.Invalid, "Unknown area.");
        return AdminResult<LinkedPharmacy>.Ok((await store.PharmacyAsync(id, await ArabicAsync(who, ct), ct))!);
    }
}
