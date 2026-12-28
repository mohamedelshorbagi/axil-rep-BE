using AxilRep.Application.Admin;
using AxilRep.Application.CoreRate;
using AxilRep.Infrastructure.Export;

namespace AxilRep.Tests;

public class CoreRateTests
{
    private readonly FakeCoreRateStore _store = new();
    private readonly Guid _am = Guid.NewGuid(), _dm = Guid.NewGuid(), _rep = Guid.NewGuid(), _other = Guid.NewGuid();
    private static readonly DateOnly Sunday = new(2026, 12, 6);

    public CoreRateTests()
    {
        _store.People.AddRange([new(_am, "Area", "area_manager", null), new(_dm, "District", "district_manager", _am), new(_rep, "Rep", "medical_rep", _dm), new(_other, "Other", "medical_rep", null)]);
        _store.Defaults.Add(new(_rep, Sunday, 4));
    }

    private CoreRateService Svc() => new(_store);
    private async Task<CoreRateRow> RowAsync(string period, DateOnly date, Guid user, Guid viewer) =>
        Assert.Single((await Svc().ReportAsync(period, date, user, viewer)).Value!.Rows);

    [Fact]
    public async Task A_day_with_a_zero_target_shows_no_achievement_but_counts_the_visits()
    {
        _store.Visits.Add(new(_rep, Sunday, 2));
        _store.Overrides.Add(new(_rep, Sunday, 0));
        var row = await RowAsync("day", Sunday, _rep, _dm);
        Assert.Equal((2, 0, (int?)null, (decimal?)null), (row.Actual, row.Target, row.Achievement, row.AveragePerWorkingDay));
    }

    [Fact]
    public async Task A_week_totals_working_days_and_leaves_out_days_off()
    {
        _store.Visits.AddRange([new(_rep, Sunday, 4), new(_rep, Sunday.AddDays(1), 2)]);
        for (var i = 2; i < 7; i++) _store.Off.Add(new(_rep, Sunday.AddDays(i)));
        var row = await RowAsync("week", Sunday.AddDays(3), _rep, _am);
        Assert.Equal((6, 8, 2, (int?)75, (decimal?)3m), (row.Actual, row.Target, row.WorkingDays, row.Achievement, row.AveragePerWorkingDay));
    }

    [Fact]
    public async Task A_week_of_zero_targets_has_no_average_and_no_achievement()
    {
        var row = await RowAsync("week", Sunday.AddDays(-7), _rep, _rep);   // before the default starts
        Assert.Equal((0, 0, (int?)null, (decimal?)null), (row.Target, row.WorkingDays, row.Achievement, row.AveragePerWorkingDay));
    }

    [Fact]
    public async Task Nobody_reads_or_sets_outside_their_tree_and_only_the_direct_manager_sets()
    {
        Assert.Equal(AdminError.Forbidden, (await Svc().ReportAsync("day", Sunday, _other, _am)).Error);
        Assert.Equal(AdminError.Forbidden, (await Svc().SetDefaultAsync(_rep, new(Sunday, 5), _am, null)).Error);
        Assert.Equal(AdminError.Forbidden, (await Svc().SetDayAsync(_dm, Sunday, 5, _dm, null)).Error);
        Assert.True((await Svc().SetDayAsync(_rep, Sunday, 0, _dm, null)).Succeeded);
        Assert.Equal(AdminError.Invalid, (await Svc().SetDayAsync(_rep, Sunday, -1, _dm, null)).Error);
        Assert.Equal(3, (await Svc().EmployeesAsync(_am)).Value!.Count);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("ar")]
    public async Task The_report_exports_to_a_workbook(string lang)
    {
        var report = (await Svc().ReportAsync("week", Sunday, null, _am)).Value!;
        var bytes = new ExcelTableExport().Xlsx(CoreRateService.Table(report, lang), lang);
        Assert.Equal("PK"u8.ToArray(), bytes[..2]);
    }
}

internal sealed class FakeCoreRateStore : ICoreRateStore
{
    public List<CoreRatePerson> People { get; } = [];
    public List<DayCount> Visits { get; } = [];
    public List<DayCount> Overrides { get; } = [];
    public List<DefaultTarget> Defaults { get; } = [];
    public List<OffDay> Off { get; } = [];

    private bool Below(Guid user, Guid manager) =>
        People.FirstOrDefault(p => p.UserId == user)?.ManagerId is { } m && (m == manager || Below(m, manager));

    public Task<bool> IsAdminAsync(Guid userId, CancellationToken ct = default) => Task.FromResult(false);
    public Task<IReadOnlyList<CoreRatePerson>> ScopeAsync(Guid viewer, bool all, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<CoreRatePerson>>(People.Where(p => all || p.UserId == viewer || Below(p.UserId, viewer)).ToList());
    public Task<DateOnly> TodayAsync(CancellationToken ct = default) => Task.FromResult(new DateOnly(2026, 12, 6));
    public Task<int> WeekStartDayAsync(CancellationToken ct = default) => Task.FromResult(7);
    public Task<string> LocaleAsync(Guid userId, CancellationToken ct = default) => Task.FromResult("en");
    public Task<IReadOnlyList<DayCount>> VisitsAsync(Guid[] users, DateOnly from, DateOnly to, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<DayCount>>(Visits.Where(v => users.Contains(v.UserId) && v.Day >= from && v.Day <= to).ToList());
    public Task<IReadOnlyList<DefaultTarget>> DefaultsAsync(Guid[] users, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<DefaultTarget>>(Defaults.Where(d => users.Contains(d.UserId)).ToList());
    public Task<IReadOnlyList<DayCount>> OverridesAsync(Guid[] users, DateOnly from, DateOnly to, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<DayCount>>(Overrides.Where(v => users.Contains(v.UserId) && v.Day >= from && v.Day <= to).ToList());
    public Task<IReadOnlyList<OffDay>> OffDaysAsync(Guid[] users, DateOnly from, DateOnly to, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<OffDay>>(Off.Where(v => users.Contains(v.UserId) && v.Day >= from && v.Day <= to).ToList());
    public Task SetDefaultAsync(Guid userId, DateOnly effectiveFrom, int visits, Guid by, AuditRecord audit, CancellationToken ct = default)
    {
        Defaults.Add(new(userId, effectiveFrom, visits));
        return Task.CompletedTask;
    }
    public Task SetDayAsync(Guid userId, DateOnly day, int? visits, Guid by, AuditRecord audit, CancellationToken ct = default)
    {
        Overrides.RemoveAll(o => o.UserId == userId && o.Day == day);
        if (visits is { } v) Overrides.Add(new(userId, day, v));
        return Task.CompletedTask;
    }
}
