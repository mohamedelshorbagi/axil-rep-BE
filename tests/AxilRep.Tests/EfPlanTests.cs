using AxilRep.Application.Admin;
using AxilRep.Application.Plans;
using AxilRep.Infrastructure.Persistence;
using AxilRep.Infrastructure.Plans;
using AxilRep.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Tests;

/// <summary>Real PostgreSQL tests (AXILR_TEST_DB): saving and reading plans, the approval flow with its history and locking, and the lists in SQL.</summary>
public class EfPlanTests
{
    private static readonly DateOnly Week = new(2026, 12, 6);
    private static string Conn => Environment.GetEnvironmentVariable(PgFactAttribute.EnvVar)!;
    private static AxilDbContext NewDb() => new(new DbContextOptionsBuilder<AxilDbContext>().UseNpgsql(Conn).Options);
    private static string Tag() => Guid.NewGuid().ToString("N")[..8];
    private static AuditRecord Audit(string a) => new(null, a, "weekly_plan", null);

    private static async Task ExecAsync(string sql)
    {
        await using var c = new NpgsqlConnection(Conn);
        await c.OpenAsync();
        await new NpgsqlCommand(sql, c).ExecuteNonQueryAsync();
    }

    private static async Task<long> ScalarAsync(string sql)
    {
        await using var c = new NpgsqlConnection(Conn);
        await c.OpenAsync();
        return Convert.ToInt64(await new NpgsqlCommand(sql, c).ExecuteScalarAsync());
    }

    private sealed record Setup(Guid Rep, Guid Manager, Guid Area, Guid DoctorA, Guid DoctorB, Guid Pharmacy, Guid ClassA);

    /// <summary>A rep with two assigned doctors (one class A with a Sun-Tue 10:00-14:00 window), one linked pharmacy and one area.</summary>
    private static async Task<Setup> ArrangeAsync()
    {
        var t = Tag();
        Setup s = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await ExecAsync($"""
            INSERT INTO app_user (id, full_name, email, locale) VALUES ('{s.Rep}', 'Rep {t}', '{s.Rep:N}@t.com', 'ar'), ('{s.Manager}', 'Mgr {t}', '{s.Manager:N}@t.com', 'en');
            INSERT INTO area (id, code, name_en, name_ar) VALUES ('{s.Area}', 'PA{t}', 'Area', 'منطقة');
            INSERT INTO customer_class (id, kind, code, name_en, name_ar) VALUES ('{s.ClassA}', 'doctor', 'A', 'A', 'أ') ON CONFLICT DO NOTHING;
            """);
        await ExecAsync($"""
            INSERT INTO doctor (id, full_name, class_id, visit_days, visit_from, visit_to) VALUES
              ('{s.DoctorA}', 'Dr A {t}', (SELECT id FROM customer_class WHERE kind = 'doctor' AND code = 'A'), ARRAY[7,1,2]::smallint[], '10:00', '14:00'), ('{s.DoctorB}', 'Dr B {t}', NULL, NULL, NULL, NULL);
            INSERT INTO pharmacy (id, system_code, name) VALUES ('{s.Pharmacy}', 'P{t}', 'Pharmacy {t}');
            INSERT INTO doctor_assignment (doctor_id, rep_id) VALUES ('{s.DoctorA}', '{s.Rep}'), ('{s.DoctorB}', '{s.Rep}');
            INSERT INTO doctor_pharmacy (doctor_id, pharmacy_id) VALUES ('{s.DoctorA}', '{s.Pharmacy}'), ('{s.DoctorB}', '{s.Pharmacy}');
            INSERT INTO rep_area (rep_id, area_id) VALUES ('{s.Rep}', '{s.Area}');
            """);
        return s;
    }

    private static IReadOnlyList<PlanDayRow> Content(Setup s, string time = "10:00") =>
    [
        new(Week, "field", "Busy day", [new PlanItemRow(time, s.DoctorA, null, false, null), new PlanItemRow("12:00", null, s.Pharmacy, false, null)]),
        new(Week.AddDays(1), "field", null, [new PlanItemRow("09:00", s.DoctorB, null, false, null)]),
        new(Week.AddDays(2), "leave", null, [])
    ];

    private static async Task<Guid> SaveAsync(Setup s, IReadOnlyList<PlanDayRow>? days = null)
    {
        await using var db = NewDb();
        var (result, id) = await new EfPlanStore(db).SaveAsync(s.Rep, Week, days ?? Content(s), s.Rep, Audit("plan.save"));
        Assert.Equal(PlanWrite.Ok, result);
        return id;
    }

    [PgFact]
    public async Task A_plan_round_trips_with_days_visits_names_and_class()
    {
        var s = await ArrangeAsync();
        var id = await SaveAsync(s);
        await using var db = NewDb();
        var store = new EfPlanStore(db);
        var p = (await store.GetAsync(id))!;
        Assert.Equal("draft", p.Status);
        Assert.Equal(Week, p.WeekStart);
        Assert.Equal(3, p.Days.Count);
        Assert.Equal("Busy day", p.Days[0].Note);
        Assert.Equal("leave", p.Days[2].DayType);
        Assert.Equal(["10:00", "12:00"], p.Days[0].Items.Select(i => i.Time));
        Assert.Equal("A", p.Days[0].Items[0].ClassCode);
        Assert.Equal(s.Pharmacy, p.Days[0].Items[1].PharmacyId);
        Assert.Equal(id, await store.FindAsync(s.Rep, Week));
        Assert.Null(await store.FindAsync(s.Rep, Week.AddDays(7)));
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM audit_log WHERE entity_type = 'weekly_plan' AND entity_id = '{id}'"));
    }

    [PgFact]
    public async Task Saving_again_replaces_the_content_and_keeps_one_plan()
    {
        var s = await ArrangeAsync();
        var id = await SaveAsync(s);
        var again = await SaveAsync(s, [new PlanDayRow(Week, "field", null, [new PlanItemRow("11:00", s.DoctorB, null, false, null)])]);
        Assert.Equal(id, again);
        await using var db = NewDb();
        var p = (await new EfPlanStore(db).GetAsync(id))!;
        Assert.Single(p.Days);
        Assert.Equal("11:00", p.Days[0].Items.Single().Time);
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM weekly_plan WHERE rep_id = '{s.Rep}'"));
    }

    [PgFact]
    public async Task The_options_come_from_the_reps_assignments_and_linked_pharmacies()
    {
        var s = await ArrangeAsync();
        await using var db = NewDb();
        var store = new EfPlanStore(db);
        var docs = await store.AssignedDoctorsAsync(s.Rep);
        Assert.Equal(2, docs.Count);
        var a = docs.Single(d => d.Id == s.DoctorA);
        Assert.Equal([7, 1, 2], a.VisitDays);
        Assert.Equal("10:00", a.VisitFrom); Assert.Equal("14:00", a.VisitTo); Assert.Equal("A", a.ClassCode);
        Assert.Null(docs.Single(d => d.Id == s.DoctorB).VisitFrom);
        Assert.Single(await store.LinkedPharmaciesAsync(s.Rep));            // linked through two doctors, listed once
        Assert.Equal(1, await store.ClassADoctorsAsync(s.Rep));
        Assert.Equal([s.Area], await store.RepAreasAsync(s.Rep));
        Assert.Contains(await store.DayTypesAsync(), t => t.Code == "field" && t.AllowsVisits);
        Assert.Contains(await store.DayTypesAsync(), t => t.Code == "leave" && !t.AllowsVisits);
        // after the doctor moves to another rep the first rep can no longer plan the doctor
        await ExecAsync($"UPDATE doctor_assignment SET ended_at = now() WHERE doctor_id = '{s.DoctorB}'");
        Assert.Single(await new EfPlanStore(NewDb()).AssignedDoctorsAsync(s.Rep));
    }

    [PgFact]
    public async Task Submitting_once_then_approving_with_changes_keeps_the_history_and_locks_the_plan()
    {
        var s = await ArrangeAsync();
        var id = await SaveAsync(s);
        await using var db = NewDb();
        var store = new EfPlanStore(db);
        Assert.Equal(PlanWrite.Ok, await store.SubmitAsync(id, s.Rep, Audit("plan.submit")));
        Assert.Equal(PlanWrite.WrongStatus, await store.SubmitAsync(id, s.Rep, Audit("plan.submit")));      // a repeat changes nothing
        Assert.Equal(PlanWrite.NotFound, await store.SubmitAsync(Guid.NewGuid(), s.Rep, Audit("plan.submit")));
        var (locked, _) = await store.SaveAsync(s.Rep, Week, Content(s), s.Rep, Audit("plan.save"));
        Assert.Equal(PlanWrite.Locked, locked);

        var changed = Content(s, "10:30");
        Assert.Equal(PlanWrite.Ok, await store.DecideAsync(id, true, s.Manager, null, "{\"moved\":1}", changed, Audit("plan.approve")));
        Assert.Equal(PlanWrite.WrongStatus, await store.DecideAsync(id, true, s.Manager, null, null, null, Audit("plan.approve")));
        var p = (await store.GetAsync(id))!;
        Assert.Equal("approved", p.Status);
        Assert.Equal(s.Manager, p.DecidedBy);
        Assert.NotNull(p.SubmittedAt); Assert.NotNull(p.DecidedAt);
        Assert.Equal("10:30", p.Days[0].Items[0].Time);
        Assert.Equal(["submitted", "edited", "approved"], p.Events.Select(e => e.Event));
        Assert.Contains("moved", p.Events[1].Details);
        Assert.NotNull(p.Events[1].ActorName);
        // the database also refuses a change to an approved plan, whoever asks
        await Assert.ThrowsAnyAsync<Exception>(() => ExecAsync($"UPDATE plan_item SET visit_time = '08:00' WHERE plan_id = '{id}'"));
    }

    [PgFact]
    public async Task Sending_back_then_editing_and_sending_again_reopens_the_plan()
    {
        var s = await ArrangeAsync();
        var id = await SaveAsync(s);
        await using var db = NewDb();
        var store = new EfPlanStore(db);
        await store.SubmitAsync(id, s.Rep, Audit("plan.submit"));
        Assert.Equal(PlanWrite.Ok, await store.DecideAsync(id, false, s.Manager, "More class A visits", null, null, Audit("plan.reject")));
        var rejected = (await store.GetAsync(id))!;
        Assert.Equal("rejected", rejected.Status);
        Assert.Equal("More class A visits", rejected.RejectReason);
        var (again, same) = await store.SaveAsync(s.Rep, Week, Content(s, "11:00"), s.Rep, Audit("plan.save"));
        Assert.Equal((PlanWrite.Ok, id), (again, same));
        var draft = (await store.GetAsync(id))!;
        Assert.Equal("draft", draft.Status);
        Assert.Null(draft.RejectReason); Assert.Null(draft.DecidedBy);
        Assert.Equal(PlanWrite.Ok, await store.SubmitAsync(id, s.Rep, Audit("plan.submit")));
        Assert.Equal(["submitted", "rejected", "reopened", "submitted"], (await store.GetAsync(id))!.Events.Select(e => e.Event));
    }

    [PgFact]
    public async Task Only_one_of_two_simultaneous_decisions_wins()
    {
        var s = await ArrangeAsync();
        var id = await SaveAsync(s);
        await using (var db = NewDb()) await new EfPlanStore(db).SubmitAsync(id, s.Rep, Audit("plan.submit"));
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(async i =>
        {
            await using var db = NewDb();
            return await new EfPlanStore(db).DecideAsync(id, i % 2 == 0, s.Manager, i % 2 == 0 ? null : "A reason that is long enough", null, null, Audit("plan.decide"));
        }));
        Assert.Equal(1, results.Count(r => r == PlanWrite.Ok));
        Assert.Equal(3, results.Count(r => r == PlanWrite.WrongStatus));
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM plan_event WHERE plan_id = '{id}' AND event IN ('approved','rejected')"));
    }

    [PgFact]
    public async Task The_database_refuses_a_doctor_who_is_not_the_reps()
    {
        var s = await ArrangeAsync();
        var stranger = Guid.NewGuid();
        await ExecAsync($"INSERT INTO doctor (id, full_name) VALUES ('{stranger}', 'Stranger')");
        await using var db = NewDb();
        await Assert.ThrowsAnyAsync<Exception>(() => new EfPlanStore(db).SaveAsync(s.Rep, Week, [new PlanDayRow(Week, "field", null, [new PlanItemRow("10:00", stranger, null, false, null)])], s.Rep, Audit("plan.save")));
        Assert.Equal(0, await ScalarAsync($"SELECT count(*) FROM plan_item i JOIN weekly_plan p ON p.id = i.plan_id WHERE p.rep_id = '{s.Rep}'"));
    }

    [PgFact]
    public async Task Lists_filter_by_status_week_rep_and_area_scope_with_submitted_plans_first()
    {
        var s = await ArrangeAsync(); var other = await ArrangeAsync();
        var mine = await SaveAsync(s);
        await using (var db = NewDb())
        {
            await new EfPlanStore(db).SaveAsync(other.Rep, Week.AddDays(-7), [], other.Rep, Audit("plan.save"));
            await new EfPlanStore(db).SubmitAsync(mine, s.Rep, Audit("plan.submit"));
        }
        await using var db2 = NewDb();
        var store = new EfPlanStore(db2);
        var inArea = await store.ListAsync(new PlanQuery(null, null, null, 0, 50), new PlanFilter(null, [s.Area]));
        Assert.Equal([mine], inArea.Items.Select(i => i.Id));
        Assert.Equal(3, inArea.Items[0].Visits);          // two on the first day, one on the second
        Assert.Equal(0, inArea.Items[0].OutsideHours);
        Assert.Empty((await store.ListAsync(new PlanQuery(null, null, null, 0, 50), new PlanFilter(null, []))).Items);
        var everyone = await store.ListAsync(new PlanQuery(null, null, null, 0, 500), new PlanFilter(null, null));
        Assert.True(everyone.Total >= 2);
        Assert.Equal("submitted", everyone.Items[0].Status);
        Assert.Equal(mine, (await store.ListAsync(new PlanQuery("submitted", s.Rep, Week, 0, 50), new PlanFilter(null, null))).Items.Single().Id);
        Assert.Equal(mine, (await store.ListAsync(new PlanQuery(null, null, null, 0, 50), new PlanFilter(s.Rep, null))).Items.Single().Id);
        Assert.Empty((await store.ListAsync(new PlanQuery("approved", s.Rep, null, 0, 50), new PlanFilter(null, null))).Items);
    }

    [PgFact]
    public async Task The_recipient_is_the_rep_with_their_language()
    {
        var s = await ArrangeAsync();
        await using var db = NewDb();
        var r = await new EfPlanStore(db).GetRepRecipientAsync(s.Rep);
        Assert.Equal((s.Rep, "ar"), r!.Value);
        Assert.Null(await new EfPlanStore(db).GetRepRecipientAsync(Guid.NewGuid()));
    }
}
