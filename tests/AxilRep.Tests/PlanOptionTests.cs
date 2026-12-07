using System.Net;
using System.Text;
using AxilRep.Application.Admin;
using AxilRep.Application.Plans;
using AxilRep.Infrastructure.Maps;
using AxilRep.Infrastructure.Persistence;
using AxilRep.Infrastructure.Plans;
using AxilRep.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Tests;

internal sealed class FakePointStore : IPlanPointStore
{
    public Dictionary<Guid, (double Lat, double Lng)> Spots { get; } = [];
    public Task<IReadOnlyList<PlanPoint>> PointsAsync(Guid repId, bool includePharmacies, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<PlanPoint>>(Spots.Select(s => new PlanPoint(s.Key, true, s.Value.Lat, s.Value.Lng)).ToList());
}

/// <summary>Road distance = 120 km per degree of straight distance, so the tests do not depend on a real map service.</summary>
internal sealed class FakeRoads : IRoadDistanceProvider
{
    public bool Fail { get; set; }
    public bool Throw { get; set; }
    public int Calls { get; private set; }
    public Task<RoadMatrix?> GetMatrixAsync(IReadOnlyList<(double Latitude, double Longitude)> p, CancellationToken ct = default)
    {
        Calls++;
        if (Throw) throw new HttpRequestException("down");
        if (Fail) return Task.FromResult<RoadMatrix?>(null);
        var m = p.Select(a => p.Select(b => (double?)(Math.Sqrt(Math.Pow(a.Latitude - b.Latitude, 2) + Math.Pow(a.Longitude - b.Longitude, 2)) * 120000)).ToArray()).ToArray();
        return Task.FromResult<RoadMatrix?>(new RoadMatrix(m, "fake"));
    }
}

public class PlanOptionTests
{
    private static readonly DateOnly Week = new(2026, 12, 6);            // a Sunday
    private readonly InMemoryPlanStore _store = new();
    private readonly FakePointStore _points = new();
    private readonly FakeRoads _roads = new();
    private readonly FakeConfigStore _config = new();
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 12, 9, 8, 0, 0, TimeSpan.Zero));   // a Wednesday
    private readonly Guid _rep = Guid.NewGuid();
    private readonly List<PlanDoctor> _doctors = [];

    private PlanCaller Rep() => new(_rep, true, false, ["global"]);
    private PlanOptionService Options() => new(_store, _points, _roads, _config);
    private PlanService Plans() => new(_store, new RecordingPlanEvents(), _config, _clock);

    private PlanDoctor Doctor(string name, double lat, double lng, string? from = null, string? to = null, int[]? days = null)
    {
        var d = new PlanDoctor(Guid.NewGuid(), name, null, days, from, to);
        _doctors.Add(d); _store.Doctors[_rep] = _doctors; _points.Spots[d.Id] = (lat, lng);
        return d;
    }

    /// <summary>Two clusters far apart: three doctors near (30.00, 31.00) and three near (31.00, 32.00).</summary>
    private void TwoClusters()
    {
        Doctor("A1", 30.00, 31.00); Doctor("A2", 30.01, 31.00); Doctor("A3", 30.00, 31.01);
        Doctor("B1", 31.00, 32.00); Doctor("B2", 31.01, 32.00); Doctor("B3", 31.00, 32.01);
    }

    [Fact]
    public async Task At_least_two_options_come_back_shortest_road_distance_first_and_each_can_be_saved_as_the_plan()
    {
        TwoClusters();
        var r = await Options().GenerateAsync(Week, new GenerateOptionsRequest(3, [7, 1], null, false, null, null), Rep());
        Assert.True(r.Succeeded, r.Message);
        var o = r.Value!;
        Assert.Equal("fake", o.DistanceSource);
        Assert.True(o.Options.Count >= 2);
        Assert.Equal(o.Options.OrderBy(x => x.TotalMetres).Select(x => x.Code), o.Options.Select(x => x.Code));

        foreach (var option in o.Options)
        {
            var ids = option.Content.Days!.SelectMany(d => d.Items!).Select(i => i.DoctorId!.Value).ToList();
            Assert.Equal(_doctors.Select(x => x.Id).Order(), ids.Order());                  // every doctor exactly once
            Assert.All(option.Content.Days!, d => Assert.True(d.Items!.Count <= 3));
            Assert.Equal(option.TotalMetres, option.DayMetres.Sum());
            var saved = await Plans().SaveMineAsync(Week, option.Content, Rep(), null);       // the option is a valid plan as it stands
            Assert.True(saved.Succeeded, option.Code + ": " + saved.Message);
        }
    }

    [Fact]
    public async Task The_best_option_keeps_each_cluster_on_its_own_day()
    {
        TwoClusters();
        var o = (await Options().GenerateAsync(Week, new GenerateOptionsRequest(3, [7, 1], null, false, null, null), Rep())).Value!;
        var best = o.Options[0];
        foreach (var day in best.Content.Days!)
        {
            var names = day.Items!.Select(i => _doctors.First(d => d.Id == i.DoctorId).Name[0]).Distinct().ToList();
            Assert.Single(names);                                                            // all A or all B on one day
        }
        Assert.True(best.TotalMetres < o.Options[^1].TotalMetres || o.Options.All(x => x.TotalMetres == best.TotalMetres));
        Assert.True(best.TotalMetres < 5 * 120000 * 0.05);                                   // a few kilometres, not the 100+ km between the clusters
    }

    [Fact]
    public async Task Without_a_map_service_or_when_it_fails_the_straight_line_estimate_is_used_and_said_so()
    {
        TwoClusters();
        foreach (var mode in new[] { "null", "throw" })
        {
            _roads.Fail = mode == "null"; _roads.Throw = mode == "throw";
            var o = (await Options().GenerateAsync(Week, new GenerateOptionsRequest(3, [7, 1], null, false, null, null), Rep())).Value!;
            Assert.Equal("straight_line_estimate", o.DistanceSource);
            Assert.True(o.Options.Count >= 2 && o.Options.All(x => x.TotalMetres > 0));
        }
        Assert.Equal(PlanOptionService.RoadFactor, 1.4);
    }

    [Fact]
    public async Task Doctors_without_a_location_are_listed_and_visit_windows_decide_the_times()
    {
        var a = Doctor("Morning", 30.0, 31.0, "10:00", "12:00");
        var nowhere = new PlanDoctor(Guid.NewGuid(), "No pin", null, null, null, null);
        _doctors.Add(nowhere);
        var o = (await Options().GenerateAsync(Week, new GenerateOptionsRequest(null, [7], null, false, "09:00", 60), Rep())).Value!;
        Assert.Equal("no_location", Assert.Single(o.Skipped).Reason);
        Assert.Equal(nowhere.Id, o.Skipped[0].DoctorId);
        var item = o.Options[0].Content.Days!.Single().Items!.Single();
        Assert.Equal(("10:00", a.Id), (item.Time, item.DoctorId));                          // moved into the doctor's window
        Assert.Equal(0, o.Options[0].OutsideHours);
    }

    [Fact]
    public async Task A_doctor_who_does_not_take_visits_on_the_planned_day_is_marked_outside_with_a_reason()
    {
        Doctor("Mondays", 30.0, 31.0, days: [1]);
        var o = (await Options().GenerateAsync(Week, new GenerateOptionsRequest(null, [7], null, false, null, null), Rep())).Value!;   // Sunday only
        var option = o.Options[0];
        Assert.Equal(1, option.OutsideHours);
        Assert.NotNull(option.Content.Days![0].Items![0].OutsideReason);
        Assert.True((await Plans().SaveMineAsync(Week, option.Content, Rep(), null)).Succeeded);
    }

    [Fact]
    public async Task Bad_requests_are_refused()
    {
        TwoClusters();
        var s = Options();
        var ok = new GenerateOptionsRequest(null, null, null, false, null, null);
        Assert.Equal(AdminError.Invalid, (await s.GenerateAsync(Week.AddDays(1), ok, Rep())).Error);                                     // not the first day of the week
        Assert.Equal(AdminError.Forbidden, (await s.GenerateAsync(Week, ok, new PlanCaller(_rep, false, true, []))).Error);
        Assert.Equal(AdminError.Invalid, (await s.GenerateAsync(Week, ok with { PerDay = 0 }, Rep())).Error);
        Assert.Equal(AdminError.Invalid, (await s.GenerateAsync(Week, ok with { WorkDays = [9] }, Rep())).Error);
        Assert.Equal(AdminError.Invalid, (await s.GenerateAsync(Week, ok with { StartTime = "9am" }, Rep())).Error);
        Assert.Equal(AdminError.Invalid, (await s.GenerateAsync(Week, ok with { SlotMinutes = 5 }, Rep())).Error);
        Assert.Equal(AdminError.Invalid, (await s.GenerateAsync(Week, ok with { DoctorIds = [Guid.NewGuid()] }, Rep())).Error);
        _points.Spots.Clear();
        Assert.Equal(AdminError.Invalid, (await s.GenerateAsync(Week, ok, Rep())).Error);                                               // nothing has a location
    }

    // ---- three-week view and copy week ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_overview_shows_three_weeks_from_this_week_with_the_plans_that_exist()
    {
        TwoClusters();
        var d = _doctors[0];
        await Plans().SaveMineAsync(Week.AddDays(7), new PlanContent([new PlanDayInput(Week.AddDays(7), "field", null, [new("10:00", d.Id, null, null)])]), Rep(), null);
        var o = (await Plans().OverviewAsync(null, Rep())).Value!;                           // today is Wednesday 2026-12-09, so this week starts Sunday 12-06
        Assert.Equal([Week, Week.AddDays(7), Week.AddDays(14)], o.Weeks.Select(w => w.WeekStart));
        Assert.Equal([false, true, false], o.Weeks.Select(w => w.Plan is not null));
        Assert.Equal(1, o.Weeks[1].Plan!.Stats.Visits);
        Assert.Equal(Week.AddDays(14), (await Plans().OverviewAsync(Week.AddDays(14), Rep())).Value!.Weeks[0].WeekStart);
        Assert.Equal(AdminError.Invalid, (await Plans().OverviewAsync(Week.AddDays(1), Rep())).Error);
        Assert.Equal(AdminError.Forbidden, (await Plans().OverviewAsync(null, new PlanCaller(_rep, false, true, []))).Error);
    }

    [Fact]
    public async Task Copying_a_week_shifts_the_visits_and_leaves_out_what_no_longer_applies()
    {
        TwoClusters();
        var gone = _doctors[1]; var kept = _doctors[0];
        await Plans().SaveMineAsync(Week, new PlanContent([
            new PlanDayInput(Week, "field", "note", [new("10:00", kept.Id, null, null), new("11:00", gone.Id, null, null)]),
            new PlanDayInput(Week.AddDays(2), "office", null, [])]), Rep(), null);
        _doctors.Remove(gone);                                                                // the doctor was moved to another rep

        var next = Week.AddDays(14);
        var r = await Plans().CopyWeekAsync(next, Week, Rep(), "1.2.3.4");
        Assert.True(r.Succeeded, r.Message);
        Assert.Equal("draft", r.Value!.Plan.Status);
        Assert.Equal([next, next.AddDays(2)], r.Value.Plan.Days.Select(d => d.Day));
        Assert.Equal(["office", "field"], r.Value.Plan.Days.Select(d => d.DayType).OrderBy(x => x == "field"));
        Assert.Equal([kept.Id], r.Value.Plan.Days.SelectMany(d => d.Items).Select(i => i.DoctorId!.Value));
        Assert.Contains("no longer assigned", Assert.Single(r.Value.Skipped));
        Assert.Contains(_store.Audits, a => a.Action == "plan.copy_week");

        // a sent plan is locked; the same week, a missing source and a bad week are refused
        await Plans().SubmitMineAsync(next, Rep(), null);
        Assert.Equal(AdminError.Conflict, (await Plans().CopyWeekAsync(next, Week, Rep(), null)).Error);
        Assert.Equal(AdminError.Invalid, (await Plans().CopyWeekAsync(Week, Week, Rep(), null)).Error);
        Assert.Equal(AdminError.NotFound, (await Plans().CopyWeekAsync(Week.AddDays(21), Week.AddDays(7), Rep(), null)).Error);
        Assert.Equal(AdminError.Invalid, (await Plans().CopyWeekAsync(next.AddDays(1), Week, Rep(), null)).Error);
    }

    // ---- the Google adapter, without Google ----------------------------------------------------------------------------------------------------

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Urls.Add(request.RequestUri!.OriginalString);
            return Task.FromResult(respond(request));
        }
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task The_google_adapter_asks_in_blocks_of_ten_and_reads_the_distances()
    {
        var h = new Handler(req =>
        {
            var q = System.Web.HttpUtility.ParseQueryString(req.RequestUri!.Query);
            var o = q["origins"]!.Split('|').Length; var d = q["destinations"]!.Split('|').Length;
            var rows = string.Join(",", Enumerable.Range(0, o).Select(_ => "{\"elements\":[" + string.Join(",", Enumerable.Range(0, d).Select(c => c == 1 && o == 10 ? "{\"status\":\"ZERO_RESULTS\"}" : "{\"status\":\"OK\",\"distance\":{\"value\":1500}}")) + "]}"));
            return Json("{\"status\":\"OK\",\"rows\":[" + rows + "]}");
        });
        var p = new GoogleRoadDistanceProvider(new HttpClient(h), new MapsOptions { Provider = "google", ApiKey = "k e y" });
        var points = Enumerable.Range(0, 12).Select(i => (30.0 + i / 100.0, 31.0)).ToList();
        var m = await p.GetMatrixAsync(points);
        Assert.Equal(4, h.Urls.Count);                                                       // 12 places = 2 x 2 blocks
        Assert.All(h.Urls, u => Assert.Contains("key=k%20e%20y", u));
        Assert.Contains("origins=30,31|30.01,31", h.Urls[0]);
        Assert.Equal("google", m!.Source);
        Assert.Equal(1500, m.Metres[0][0]);
        Assert.Null(m.Metres[0][1]);                                                        // an element Google could not route stays empty (the planner estimates it)
        Assert.Equal(1500, m.Metres[11][11]);
    }

    [Fact]
    public async Task The_google_adapter_gives_nothing_without_a_key_or_when_google_refuses()
    {
        var refused = new GoogleRoadDistanceProvider(new HttpClient(new Handler(_ => Json("{\"status\":\"REQUEST_DENIED\",\"rows\":[]}"))), new MapsOptions { ApiKey = "k" });
        Assert.Null(await refused.GetMatrixAsync([(30.0, 31.0), (30.1, 31.0)]));
        var http500 = new GoogleRoadDistanceProvider(new HttpClient(new Handler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError))), new MapsOptions { ApiKey = "k" });
        Assert.Null(await http500.GetMatrixAsync([(30.0, 31.0)]));
        var h = new Handler(_ => Json("{}"));
        Assert.Null(await new GoogleRoadDistanceProvider(new HttpClient(h), new MapsOptions()).GetMatrixAsync([(30.0, 31.0)]));
        Assert.Empty(h.Urls);
    }

    // ---- real database: the map positions -----------------------------------------------------------------------------------------------------

    [PgFact]
    public async Task The_point_store_returns_assigned_doctors_and_linked_pharmacies_that_have_a_position()
    {
        var conn = Environment.GetEnvironmentVariable(PgFactAttribute.EnvVar)!;
        var t = Guid.NewGuid().ToString("N")[..8];
        Guid rep = Guid.NewGuid(), located = Guid.NewGuid(), unlocated = Guid.NewGuid(), pharmacy = Guid.NewGuid(), noPin = Guid.NewGuid();
        await using (var c = new NpgsqlConnection(conn))
        {
            await c.OpenAsync();
            await new NpgsqlCommand($"""
                INSERT INTO app_user (id, full_name, email) VALUES ('{rep}', 'Rep {t}', '{rep:N}@t.com');
                INSERT INTO doctor (id, full_name, latitude, longitude) VALUES ('{located}', 'Dr L {t}', 30.05, 31.25), ('{unlocated}', 'Dr U {t}', NULL, NULL);
                INSERT INTO pharmacy (id, system_code, name, latitude, longitude) VALUES ('{pharmacy}', 'PP{t}', 'Ph {t}', 30.06, 31.26), ('{noPin}', 'PN{t}', 'Ph2 {t}', NULL, NULL);
                INSERT INTO doctor_assignment (doctor_id, rep_id) VALUES ('{located}', '{rep}'), ('{unlocated}', '{rep}');
                INSERT INTO doctor_pharmacy (doctor_id, pharmacy_id) VALUES ('{located}', '{pharmacy}'), ('{located}', '{noPin}');
                """, c).ExecuteNonQueryAsync();
        }
        await using var db = new AxilDbContext(new DbContextOptionsBuilder<AxilDbContext>().UseNpgsql(conn).Options);
        var store = new EfPlanPointStore(db);
        var doctorsOnly = await store.PointsAsync(rep, false);
        Assert.Equal((located, true), (doctorsOnly.Single().Id, doctorsOnly.Single().IsDoctor));
        Assert.Equal(30.05, doctorsOnly.Single().Latitude, 6);
        var both = await store.PointsAsync(rep, true);
        Assert.Equal([(located, true), (pharmacy, false)], both.Select(x => (x.Id, x.IsDoctor)).OrderByDescending(x => x.Item2));
    }
}
