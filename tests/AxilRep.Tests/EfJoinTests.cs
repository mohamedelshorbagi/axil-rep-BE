using AxilRep.Application.Admin;
using AxilRep.Application.Plans;
using AxilRep.Infrastructure.Persistence;
using AxilRep.Infrastructure.Plans;
using AxilRep.Infrastructure.Visits;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Tests;

/// <summary>Real PostgreSQL tests (AXILR_TEST_DB, schema with V029): joining, rewriting a joined plan and a manager's visit without GPS.</summary>
public class EfJoinTests
{
    private static readonly DateOnly Week = new(2026, 12, 6);
    private static string Conn => Environment.GetEnvironmentVariable(PgFactAttribute.EnvVar)!;
    private static AxilDbContext NewDb() => new(new DbContextOptionsBuilder<AxilDbContext>().UseNpgsql(Conn).Options);
    private static AuditRecord Audit(string a) => new(null, a, "plan_item", null);

    private static async Task ExecAsync(string sql)
    {
        await using var c = new NpgsqlConnection(Conn);
        await c.OpenAsync();
        await new NpgsqlCommand(sql, c).ExecuteNonQueryAsync();
    }

    [PgFact]
    public async Task Join_leave_rewrite_and_a_managers_own_visit()
    {
        Guid am = Guid.NewGuid(), dm = Guid.NewGuid(), rep = Guid.NewGuid(), doctor = Guid.NewGuid();
        await ExecAsync($"""
            INSERT INTO app_user (id, full_name, email) VALUES ('{am}', 'AM', '{am:N}@t.com'), ('{dm}', 'DM', '{dm:N}@t.com'), ('{rep}', 'Rep', '{rep:N}@t.com');
            UPDATE app_user SET manager_id = '{am}' WHERE id = '{dm}';
            UPDATE app_user SET manager_id = '{dm}' WHERE id = '{rep}';
            INSERT INTO user_role (user_id, role_id) SELECT u, r.id FROM role r, (VALUES ('{am}'::uuid, 'area_manager'), ('{dm}'::uuid, 'district_manager')) x(u, code) WHERE r.code = x.code;
            INSERT INTO doctor (id, full_name) VALUES ('{doctor}', 'Dr Join');
            INSERT INTO doctor_assignment (doctor_id, rep_id) VALUES ('{doctor}', '{rep}');
            """);
        IReadOnlyList<PlanDayRow> days = [new(Week, "field", null, [new PlanItemRow("10:00", doctor, null, false, null)])];

        await using var db = NewDb();
        var plans = new EfPlanStore(db);
        var joins = new EfJoinStore(db);
        var (_, planId) = await plans.SaveAsync(rep, Week, days, rep, Audit("plan.save"));
        await plans.SubmitAsync(planId, rep, Audit("plan.submit"));
        var item = (await plans.GetAsync(planId))!.Days[0].Items[0].Id;

        Assert.True((await joins.JoinAsync(item, dm, rep, Audit("visit.join"))).Ok);
        Assert.True((await joins.JoinAsync(item, am, rep, Audit("visit.join"))).Ok);
        Assert.Equal(3, (await joins.ItemAsync(item))!.VisitType);
        Assert.True(await plans.BusyAsync(dm, Week, "10:00", null));
        Assert.Equal(2, (await joins.TeamAsync(am, Week)).Single(v => v.ItemId == item).Participants.Count);
        Assert.True((await joins.LeaveAsync(item, am, Audit("visit.leave"))).Ok);

        // approving with changes keeps the visit's row, so the person who joined stays on it
        IReadOnlyList<PlanDayRow> moved = [new(Week, "field", null, [new PlanItemRow("11:00", doctor, null, false, null)])];
        Assert.Equal(PlanWrite.Ok, await plans.DecideAsync(planId, true, dm, null, "{}", moved, Audit("plan.approve")));
        var kept = (await plans.GetAsync(planId))!.Days[0].Items.Single();
        Assert.Equal((item, "11:00", 2), (kept.Id, kept.Time, kept.VisitType));

        // the district manager plans the same doctor and marks the visit done without a position
        var (_, own) = await plans.SaveAsync(dm, Week, days, dm, Audit("plan.save"));
        var ownItem = (await plans.GetAsync(own))!.Days[0].Items[0].Id;
        var done = await joins.CompleteOwnAsync(ownItem, dm, doctor, Audit("visit.complete_manual"));
        Assert.True(done.Ok, done.Refused);
        var visit = (await joins.ItemAsync(ownItem))!;
        var view = (await new EfVisitStore(db).GetAsync(visit.VisitId!.Value))!;
        Assert.Equal(("manual", "completed", (decimal?)null), (view.CheckInMethod, view.Status, view.Latitude));
    }
}
