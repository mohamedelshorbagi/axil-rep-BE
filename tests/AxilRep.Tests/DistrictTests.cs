using AxilRep.Application.Admin;
using AxilRep.Application.District;
using AxilRep.Application.FieldWork;
using AxilRep.Application.Notifications;
using AxilRep.Application.Sms;
using AxilRep.Application.Visits;
using AxilRep.Infrastructure.District;
using AxilRep.Infrastructure.FieldWork;
using AxilRep.Infrastructure.Persistence;
using AxilRep.Infrastructure.Sms;
using AxilRep.Infrastructure.Visits;
using AxilRep.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Tests;

/// <summary>Real PostgreSQL tests (AXILR_TEST_DB, schema V001-V027) for the district manager APIs: team scope, sample planning and requests, report, joint visits, pharmacies, dashboard, presentations.</summary>
public class DistrictTests
{
    private sealed class NoSms : ISmsSender
    {
        public string ProviderName => "none";
        public Task<SmsSendResult> SendAsync(string phone, string body, CancellationToken ct = default) => Task.FromResult(new SmsSendResult(true, "m", null));
    }

    private static string Conn => Environment.GetEnvironmentVariable(PgFactAttribute.EnvVar)!;
    private static AxilDbContext NewDb() => new(new DbContextOptionsBuilder<AxilDbContext>().UseNpgsql(Conn).Options);
    private static string Tag() => Guid.NewGuid().ToString("N")[..8];
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 11, 20, 10, 0, 0, TimeSpan.Zero));
    private readonly FakeNotificationStore _notes = new();

    private NotificationService Notify() => new(_notes, new FakePushSender(), new SmsService(new NoSms(), new InMemorySmsMessageStore(), new SmsOptions(), _clock), _clock);
    private TeamSampleService Samples() => new(new EfDistrictStore(NewDb()), Notify());
    private DistrictService District() => new(new EfDistrictStore(NewDb()), _clock);
    private FieldWorkService Field() => new(new EfFieldWorkStore(NewDb()), Notify(), _clock);

    private static async Task ExecAsync(string sql)
    {
        await using var c = new NpgsqlConnection(Conn); await c.OpenAsync();
        await new NpgsqlCommand(sql, c).ExecuteNonQueryAsync();
    }
    private static async Task<T> ScalarAsync<T>(string sql)
    {
        await using var c = new NpgsqlConnection(Conn); await c.OpenAsync();
        return (T)(await new NpgsqlCommand(sql, c).ExecuteScalarAsync())!;
    }
    private static async Task<Guid> UserAsync(Guid? manager = null, string? role = null, bool active = true)
    {
        var id = Guid.NewGuid();
        await ExecAsync($"INSERT INTO app_user (id, full_name, email, is_active, manager_id) VALUES ('{id}', 'U {Tag()}', '{id:N}@t.com', {active}, {(manager is { } m ? $"'{m}'" : "NULL")})");
        if (role is not null) await ExecAsync($"INSERT INTO user_role (user_id, role_id) SELECT '{id}', id FROM role WHERE code = '{role}'");
        return id;
    }
    private static Task<Guid> RepAsync(Guid manager) => UserAsync(manager, "medical_rep");
    private static async Task<Guid> ProductAsync(Guid? line = null)
    {
        var l = line ?? await LineAsync(); var p = Guid.NewGuid();
        await ExecAsync($"INSERT INTO product (id, code, line_id, name_en, name_ar, pharmacy_price, public_price) VALUES ('{p}', 'P{Tag()}', '{l}', 'Prod {Tag()}', 'منتج', 10, 12)");
        return p;
    }
    private static async Task<Guid> LineAsync(string? name = null)
    {
        var l = Guid.NewGuid();
        await ExecAsync($"INSERT INTO product_line (id, code, name_en, name_ar) VALUES ('{l}', 'L{Tag()}', '{name ?? "Line " + Tag()}', 'خط')");
        return l;
    }
    private static async Task<Guid> DoctorFor(Guid rep, Guid? cls = null)
    {
        var d = Guid.NewGuid();
        await ExecAsync($"INSERT INTO doctor (id, full_name, class_id) VALUES ('{d}', 'Dr {Tag()}', {(cls is { } c ? $"'{c}'" : "NULL")})");
        await ExecAsync($"INSERT INTO doctor_assignment (doctor_id, rep_id) VALUES ('{d}', '{rep}')");
        return d;
    }
    private static async Task<Guid> VisitAsync(Guid rep, Guid doctor, DateTimeOffset at, Guid? planItem = null, bool signed = false)
    {
        var v = Guid.NewGuid(); var sig = "NULL";
        if (signed)
        {
            var f = Guid.NewGuid();
            await ExecAsync($"INSERT INTO stored_file (id, owner_type, owner_id, storage_key, content_type, size_bytes) VALUES ('{f}', 'visit', '{v}', 'k/{f}', 'image/png', 10)");
            sig = $"'{f}'";
        }
        await ExecAsync($"""
            INSERT INTO visit (id, rep_id, doctor_id, plan_item_id, client_visit_id, latitude, longitude, within_zone, status, device_time, signature_file_id)
            VALUES ('{v}', '{rep}', '{doctor}', {(planItem is { } p ? $"'{p}'" : "NULL")}, '{Guid.NewGuid()}', 30, 31, true, 'checked_in', '{at:O}', {sig})
            """);
        return v;
    }
    private static Task GiveAsync(Guid visit, Guid product, int units) =>
        ExecAsync($"INSERT INTO visit_sample (visit_id, product_id, units) VALUES ('{visit}', '{product}', {units})");
    private static async Task<Guid> RequestAsync(Guid rep, Guid product, int units)
    {
        var id = Guid.NewGuid();
        await ExecAsync($"INSERT INTO sample_request (id, rep_id, product_id, units, reason) VALUES ('{id}', '{rep}', '{product}', {units}, 'Busy week')");
        return id;
    }
    private static DistrictCaller Mgr(Guid id) => new(id, false);

    // ---- team scope

    [PgFact]
    public async Task A_manager_works_with_every_active_rep_below_them_and_an_admin_with_all_reps()
    {
        var mgr = await UserAsync(role: "district_manager"); var sub = await UserAsync(mgr, "district_manager");
        var direct = await RepAsync(mgr); var deep = await RepAsync(sub); var outsider = await RepAsync(await UserAsync());
        await UserAsync(mgr, "medical_rep", active: false); await UserAsync(mgr, "tele_sales");
        var team = await new EfDistrictStore(NewDb()).TeamAsync(mgr, false);
        Assert.Equal(new[] { direct, deep }.OrderBy(x => x), team.Select(t => t.Id).OrderBy(x => x));
        var all = (await new EfDistrictStore(NewDb()).TeamAsync(mgr, true)).Select(t => t.Id).ToList();
        Assert.Contains(outsider, all); Assert.Contains(deep, all); Assert.DoesNotContain(mgr, all);
    }

    // ---- sample requests

    [PgFact]
    public async Task An_approved_request_fills_the_bag_once_and_the_first_decision_is_final()
    {
        var mgr = await UserAsync(); var rep = await RepAsync(mgr); var product = await ProductAsync(); var req = await RequestAsync(rep, product, 20);
        var page = (await Samples().RequestsAsync("pending", 0, 20, Mgr(mgr))).Value!;
        var item = Assert.Single(page.Items); Assert.Equal(1, page.Total);
        Assert.Equal((req, rep, 20, 0, "pending"), (item.Id, item.RepId, item.Units, item.LeftInBag, item.Status));

        var ok = (await Samples().DecideAsync(req, new DecideSampleRequest(true, null), Mgr(mgr), null)).Value!;
        Assert.Equal(("approved", 20), (ok.Status, ok.LeftInBag)); Assert.NotNull(ok.DecidedAt);
        Assert.Equal(20, await ScalarAsync<int>($"SELECT units FROM sample_balance WHERE rep_id = '{rep}' AND product_id = '{product}'"));
        Assert.Equal(1L, await ScalarAsync<long>($"SELECT count(*) FROM sample_movement WHERE sample_request_id = '{req}'"));

        var again = await Samples().DecideAsync(req, new DecideSampleRequest(false, "Changed my mind"), Mgr(mgr), null);
        Assert.Equal(AdminError.Conflict, again.Error);
        Assert.Equal(20, await ScalarAsync<int>($"SELECT units FROM sample_balance WHERE rep_id = '{rep}' AND product_id = '{product}'"));
        Assert.Contains(_notes.Notifications, n => n.UserId == rep && n.EventType == "sample_request.approved");
        Assert.Equal(1L, await ScalarAsync<long>($"SELECT count(*) FROM audit_log WHERE entity_id = '{req}' AND action = 'sample_request.approve'"));
    }

    [PgFact]
    public async Task A_rejection_needs_a_reason_and_a_request_outside_the_team_is_not_found()
    {
        var mgr = await UserAsync(); var rep = await RepAsync(mgr); var product = await ProductAsync(); var req = await RequestAsync(rep, product, 5);
        Assert.Equal(AdminError.Invalid, (await Samples().DecideAsync(req, new DecideSampleRequest(false, "  "), Mgr(mgr), null)).Error);
        var other = await UserAsync();
        Assert.Equal(AdminError.NotFound, (await Samples().DecideAsync(req, new DecideSampleRequest(true, null), Mgr(other), null)).Error);
        Assert.Empty((await Samples().RequestsAsync(null, 0, 20, Mgr(other))).Value!.Items);
        var no = (await Samples().DecideAsync(req, new DecideSampleRequest(false, "Stock is short"), Mgr(mgr), null)).Value!;
        Assert.Equal(("rejected", "Stock is short", 0), (no.Status, no.RejectReason, no.LeftInBag));
        Assert.Equal(0L, await ScalarAsync<long>($"SELECT count(*) FROM sample_movement WHERE rep_id = '{rep}'"));
        Assert.Equal(AdminError.Invalid, (await Samples().RequestsAsync("maybe", 0, 20, Mgr(mgr))).Error);
    }

    // ---- allocation plan

    [PgFact]
    public async Task A_manager_plans_a_months_units_for_their_reps_only()
    {
        var mgr = await UserAsync(); var rep = await RepAsync(mgr); var p1 = await ProductAsync(); var p2 = await ProductAsync();
        await ExecAsync($"INSERT INTO stock_batch (product_id, batch_no, expiry_date) VALUES ('{p1}', 'B{Tag()}', '2027-06-30')");
        var saved = (await Samples().SaveAllocationAsync(new SaveAllocationRequest("2026-12", [new(rep, p1, 40), new(rep, p2, 10)]), Mgr(mgr), null)).Value!;
        Assert.Equal("2026-12", saved.Month);
        var row = Assert.Single(saved.Reps);
        Assert.Equal((40, 10), (row.Units[p1], row.Units[p2]));
        Assert.Contains(saved.Products, p => p.Id == p1);

        var cleared = (await Samples().SaveAllocationAsync(new SaveAllocationRequest("2026-12", [new(rep, p2, 0)]), Mgr(mgr), null)).Value!;
        Assert.Equal((40, 0), (cleared.Reps[0].Units[p1], cleared.Reps[0].Units[p2]));
        Assert.Empty((await Samples().AllocationAsync("2027-01", Mgr(mgr))).Value!.Reps[0].Units);
        Assert.Equal(0L, await ScalarAsync<long>($"SELECT count(*) FROM sample_movement WHERE rep_id = '{rep}'")); // planning moves no stock

        var outsider = await RepAsync(await UserAsync());
        Assert.Equal(AdminError.NotFound, (await Samples().SaveAllocationAsync(new SaveAllocationRequest("2026-12", [new(outsider, p1, 1)]), Mgr(mgr), null)).Error);
        Assert.Equal(AdminError.Invalid, (await Samples().SaveAllocationAsync(new SaveAllocationRequest("2026-12", [new(rep, p1, -1)]), Mgr(mgr), null)).Error);
        Assert.Equal(AdminError.Invalid, (await Samples().SaveAllocationAsync(new SaveAllocationRequest("12/2026", [new(rep, p1, 1)]), Mgr(mgr), null)).Error);
        Assert.Equal(AdminError.Invalid, (await Samples().SaveAllocationAsync(new SaveAllocationRequest("2026-12", [new(rep, Guid.NewGuid(), 1)]), Mgr(mgr), null)).Error);
    }

    // ---- report

    [PgFact]
    public async Task The_report_counts_units_doctors_and_signed_visits_per_rep_in_the_date_range()
    {
        var mgr = await UserAsync(); var rep = await RepAsync(mgr); var p = await ProductAsync();
        var d1 = await DoctorFor(rep); var d2 = await DoctorFor(rep);
        await GiveAsync(await VisitAsync(rep, d1, new(2026, 11, 3, 9, 0, 0, TimeSpan.Zero), signed: true), p, 4);
        await GiveAsync(await VisitAsync(rep, d2, new(2026, 11, 4, 9, 0, 0, TimeSpan.Zero)), p, 6);
        await GiveAsync(await VisitAsync(rep, d2, new(2026, 12, 4, 9, 0, 0, TimeSpan.Zero)), p, 50); // outside the range
        var r = (await Samples().ReportAsync(new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 30), Mgr(mgr))).Value!;
        Assert.Equal(10, Assert.Single(r.ByProduct).Units);
        var row = Assert.Single(r.ByRep);
        Assert.Equal((10, 2, 50), (row.Units, row.Doctors, row.SignedPct));
        Assert.Equal(AdminError.Invalid, (await Samples().ReportAsync(new DateOnly(2026, 11, 30), new DateOnly(2026, 11, 1), Mgr(mgr))).Error);
    }

    // ---- joint visits

    [PgFact]
    public async Task Only_the_asked_manager_proposes_a_time_or_confirms_and_only_while_it_is_open()
    {
        var mgr = await UserAsync(); var rep = await RepAsync(mgr); var doc = await DoctorFor(rep);
        var visit = await VisitAsync(rep, doc, new(2026, 11, 18, 9, 0, 0, TimeSpan.Zero));
        var asked = (await Field().RequestJointAsync(new JointVisitInput(mgr, null, visit, "Key doctor"), new FieldCaller(rep, true, false, false, []), null)).Value!;
        var me = new FieldCaller(mgr, false, false, true, []);

        var page = (await Field().JointDeskAsync("pending", 0, 20, me)).Value!;
        var item = Assert.Single(page.Items);
        Assert.Equal((asked.Id, rep, "pending", "Key doctor"), (item.Id, item.RepId, item.Status, item.Reason));
        Assert.StartsWith("Dr ", item.DoctorName);

        var stranger = new FieldCaller(await UserAsync(), false, false, true, []);
        Assert.Equal(AdminError.NotFound, (await Field().ConfirmJointAsync(asked.Id, stranger, null)).Error);
        Assert.Equal(AdminError.Invalid, (await Field().ProposeJointAsync(asked.Id, new(_clock.GetUtcNow().AddHours(-1)), me, null)).Error);
        var at = _clock.GetUtcNow().AddDays(2);
        Assert.Equal(at, (await Field().ProposeJointAsync(asked.Id, new(at), me, null)).Value!.ProposedFor);
        Assert.Contains(_notes.Notifications, n => n.UserId == rep && n.EventType == "joint_visit.proposed");

        Assert.Equal("confirmed", (await Field().ConfirmJointAsync(asked.Id, me, null)).Value!.Status);
        Assert.Equal(AdminError.Conflict, (await Field().ProposeJointAsync(asked.Id, new(at.AddDays(1)), me, null)).Error);
        Assert.Equal(AdminError.Conflict, (await Field().ConfirmJointAsync(asked.Id, me, null)).Error);
        Assert.Single((await Field().JointDeskAsync("confirmed", 0, 20, me)).Value!.Items);
        Assert.Empty((await Field().JointDeskAsync("pending", 0, 20, me)).Value!.Items);
    }

    // ---- pharmacies

    [PgFact]
    public async Task A_manager_adds_a_nearby_pharmacy_and_sees_the_pharmacies_of_their_teams_doctors()
    {
        var mgr = await UserAsync(); var rep = await RepAsync(mgr); var doc = await DoctorFor(rep);
        var gov = Guid.NewGuid(); var area = Guid.NewGuid();
        await ExecAsync($"INSERT INTO area (id, code, name_en, name_ar) VALUES ('{gov}', 'G{Tag()}', 'Giza {Tag()}', 'الجيزة')");
        await ExecAsync($"INSERT INTO area (id, code, name_en, name_ar, parent_id) VALUES ('{area}', 'A{Tag()}', 'Dokki', 'الدقي', '{gov}')");
        var linked = Guid.NewGuid(); var name = $"Linked {Tag()}";
        await ExecAsync($"INSERT INTO pharmacy (id, system_code, name, area_id) VALUES ('{linked}', 'X{Tag()}', '{name}', '{area}')");
        await ExecAsync($"INSERT INTO doctor_pharmacy (doctor_id, pharmacy_id) VALUES ('{doc}', '{linked}')");

        var areas = (await District().AreasAsync(Mgr(mgr))).Value!;
        Assert.Contains(areas, a => a.Id == area && a.Governorate.StartsWith("Giza"));
        Assert.DoesNotContain(areas, a => a.Id == gov); // a governorate with areas under it is not offered

        var added = (await District().AddPharmacyAsync(new NewPharmacy($"  Nile {Tag()} ", area, "12 Tahrir St", "+20 100 000 0000"), Mgr(mgr), null)).Value!;
        Assert.StartsWith("PH-", added.SystemCode); Assert.False(added.AppRegistered); Assert.Equal("Dokki", added.AreaName);
        Assert.Equal(1L, await ScalarAsync<long>($"SELECT count(*) FROM audit_log WHERE entity_id = '{added.Id}' AND action = 'pharmacy.add_nearby'"));

        var mine = (await District().LinkedAsync(null, 0, 100, Mgr(mgr))).Value!;
        Assert.Equal(2, mine.Total);
        var l = Assert.Single(mine.Items, x => x.Id == linked);
        Assert.Single(l.Doctors); Assert.Null(l.LastMonthSales);
        Assert.Single((await District().LinkedAsync(name, 0, 100, Mgr(mgr))).Value!.Items);
        Assert.Empty((await District().LinkedAsync("100%_none", 0, 100, Mgr(mgr))).Value!.Items);
        Assert.Equal(0, (await District().LinkedAsync(null, 0, 100, Mgr(await UserAsync()))).Value!.Total);

        Assert.Equal(AdminError.Invalid, (await District().AddPharmacyAsync(new NewPharmacy("", area, "x", null), Mgr(mgr), null)).Error);
        Assert.Equal(AdminError.Invalid, (await District().AddPharmacyAsync(new NewPharmacy("Ok", Guid.NewGuid(), "x", null), Mgr(mgr), null)).Error);
        Assert.Equal(AdminError.Invalid, (await District().AddPharmacyAsync(new NewPharmacy("Ok", area, "x", "call me"), Mgr(mgr), null)).Error);
    }

    // ---- dashboard

    [PgFact]
    public async Task The_dashboard_counts_adherence_coverage_off_schedule_samples_and_waiting_items()
    {
        var mgr = await UserAsync(); var rep = await RepAsync(mgr); var p = await ProductAsync();
        var cls = Guid.NewGuid(); var code = $"C{Tag()}";
        await ExecAsync($"INSERT INTO customer_class (id, kind, code, name_en, name_ar) VALUES ('{cls}', 'doctor', '{code}', 'A', 'أ')");
        var d1 = await DoctorFor(rep, cls); var d2 = await DoctorFor(rep, cls); var d3 = await DoctorFor(rep);
        var plan = Guid.NewGuid(); var i1 = Guid.NewGuid(); var i2 = Guid.NewGuid();
        await ExecAsync($"INSERT INTO weekly_plan (id, rep_id, week_start) VALUES ('{plan}', '{rep}', '2026-11-15')");
        await ExecAsync($"INSERT INTO plan_day (plan_id, day) VALUES ('{plan}', '2026-11-16')");
        await ExecAsync($"INSERT INTO plan_item (id, plan_id, day, visit_time, doctor_id) VALUES ('{i1}', '{plan}', '2026-11-16', '09:00', '{d1}'), ('{i2}', '{plan}', '2026-11-16', '11:00', '{d2}')");
        await ExecAsync($"UPDATE weekly_plan SET status = 'submitted', submitted_at = now() WHERE id = '{plan}'");
        await ExecAsync($"UPDATE weekly_plan SET status = 'approved', decided_at = now(), decided_by = '{mgr}' WHERE id = '{plan}'");
        var v1 = await VisitAsync(rep, d1, new(2026, 11, 16, 8, 0, 0, TimeSpan.Zero), i1);
        await GiveAsync(v1, p, 5);
        await VisitAsync(rep, d3, new(2026, 11, 17, 8, 0, 0, TimeSpan.Zero)); // off schedule
        await VisitAsync(rep, d3, new(2026, 10, 10, 8, 0, 0, TimeSpan.Zero)); // October, off schedule
        await RequestAsync(rep, p, 3);
        var line = await LineAsync($"Cardio {Tag()}");
        await ExecAsync("INSERT INTO target_period (period_start, period_end) VALUES ('2026-10-01', '2026-12-31') ON CONFLICT (period_start, period_end) DO NOTHING");
        var period = await ScalarAsync<Guid>("SELECT id FROM target_period WHERE period_start = '2026-10-01' AND period_end = '2026-12-31'");
        await ExecAsync($"INSERT INTO product_line_target (period_id, rep_id, product_line_id, amount) VALUES ('{period}', '{rep}', '{line}', 90000)");

        var d = (await District().DashboardAsync("2026-11", Mgr(mgr))).Value!;
        Assert.Equal(("2026-11", 1, 3), (d.Month, d.RepCount, d.DoctorCount));
        Assert.Equal((1, 2), (d.Adherence.Done, d.Adherence.Planned));
        Assert.Null(d.Adherence.PreviousPct);
        Assert.Equal((2, 3, 33), (d.Coverage.Covered, d.Coverage.Total, d.Coverage.PreviousPct)); // October: doctor 3 only
        Assert.Equal((1, 1), (d.OffSchedule.Count, d.OffSchedule.Previous));
        Assert.Equal((5, 1, 1), (d.SamplesGiven.Units, d.SamplesGiven.Products, d.SamplesGiven.PendingRequests));
        Assert.Equal(20, d.VisitsPerDay.Count); // the clock says 20 November
        Assert.Equal((2, 1), (d.VisitsPerDay[15].Planned, d.VisitsPerDay[15].Done));
        var c = Assert.Single(d.CoverageByClass, x => x.ClassCode == code); Assert.Equal((1, 2), (c.Covered, c.Total));
        Assert.Equal((51, 92), (d.Sales.ElapsedDays, d.Sales.PeriodDays));
        var lineName = await ScalarAsync<string>($"SELECT name_en FROM product_line WHERE id = '{line}'");
        Assert.Equal(90000m, Assert.Single(d.Sales.Lines, x => x.Name == lineName).Target);
        Assert.Equal(6, d.Trends.Adherence.Count); Assert.Equal(50, d.Trends.Adherence[^1]); Assert.Equal(1, d.Trends.OffSchedule[^2]);
        Assert.Equal(48, d.WeekPlans.Week);
        Assert.Equal("not_sent", Assert.Single(d.WeekPlans.Rows).Status);
        Assert.Contains(d.Waiting, w => w.Kind == "samples" && w.Link == "/samples/requests");
        var r = Assert.Single(d.Reps); Assert.Equal((2, 1, 3, 2, 1, 5), (r.Planned, r.Done, r.Doctors, r.Covered, r.OffSchedule, r.Samples));
        Assert.Equal(AdminError.Invalid, (await District().DashboardAsync("November", Mgr(mgr))).Error);
    }

    // ---- presentations

    [PgFact]
    public async Task A_visits_presentations_add_up_the_seconds_per_slide()
    {
        var rep = await RepAsync(await UserAsync()); var doc = await DoctorFor(rep);
        var visit = await VisitAsync(rep, doc, new(2026, 11, 18, 9, 0, 0, TimeSpan.Zero));
        var deck = Guid.NewGuid(); var version = Guid.NewGuid(); var file = Guid.NewGuid();
        await ExecAsync($"INSERT INTO stored_file (id, owner_type, owner_id, storage_key, content_type, size_bytes) VALUES ('{file}', 'deck_version', '{version}', 'd/{file}', 'application/pdf', 10)");
        await ExecAsync($"INSERT INTO deck (id, title) VALUES ('{deck}', 'Cardio deck')");
        await ExecAsync($"INSERT INTO deck_version (id, deck_id, version_no, kind, file_id, slide_count) VALUES ('{version}', '{deck}', 1, 'pdf', '{file}', 5)");
        await ExecAsync($"UPDATE deck_version SET status = 'published', published_at = now() WHERE id = '{version}'");
        foreach (var (slide, secs) in new[] { (1, 10), (2, 20), (1, 5) })
            await ExecAsync($"INSERT INTO slide_usage_event (visit_id, deck_version_id, slide_no, seconds, client_event_id) VALUES ('{visit}', '{version}', {slide}, {secs}, '{Guid.NewGuid()}')");

        var svc = new VisitService(new EfVisitStore(NewDb()));
        var shown = (await svc.PresentationsAsync(visit, new VisitCaller(rep, true, false, []))).Value!;
        var p = Assert.Single(shown);
        Assert.Equal((deck, "Cardio deck", 1, (int?)5), (p.DeckId, p.Title, p.VersionNo, p.SlideCount));
        Assert.Equal(new[] { (1, 15), (2, 20) }, p.Slides.Select(s => (s.SlideNo, s.Seconds)));
        Assert.Equal(AdminError.NotFound, (await svc.PresentationsAsync(visit, new VisitCaller(Guid.NewGuid(), true, false, []))).Error);
    }
}
