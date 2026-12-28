using AxilRep.Application.Admin;
using AxilRep.Application.CoreRate;
using AxilRep.Infrastructure.Admin;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AxilRep.Infrastructure.CoreRate;

public sealed class EfCoreRateStore(AxilDbContext db) : ICoreRateStore
{
    // the day a visit counts on: a manager's visit marked done belongs to the day it was planned
    private static readonly string VisitDay =
        $"(CASE WHEN v.check_in_method = 'manual' AND i.day IS NOT NULL THEN i.day ELSE {LocalTime.Day("coalesce(v.device_time, v.created_at)")} END)";

    public async Task<bool> IsAdminAsync(Guid userId, CancellationToken ct = default) =>
        await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (SELECT 1 FROM user_role ur JOIN role r ON r.id = ur.role_id WHERE ur.user_id = {userId} AND r.code = 'admin') AS "Value"
            """).SingleAsync(ct);

    public async Task<IReadOnlyList<CoreRatePerson>> ScopeAsync(Guid viewer, bool all, CancellationToken ct = default) =>
        await db.Database.SqlQuery<CoreRatePerson>($"""
            SELECT u.id AS "UserId", u.full_name AS "Name", min(r.code) AS "Role", u.manager_id AS "ManagerId"
            FROM app_user u JOIN user_role ur ON ur.user_id = u.id JOIN role r ON r.id = ur.role_id
            WHERE r.code IN ('medical_rep', 'district_manager', 'area_manager') AND u.is_active
              AND ({all} OR u.id = {viewer} OR is_below(u.id, {viewer}))
            GROUP BY u.id, u.full_name, u.manager_id ORDER BY u.full_name, u.id
            """).ToListAsync(ct);

    public async Task<DateOnly> TodayAsync(CancellationToken ct = default) =>
        await db.Database.SqlQueryRaw<DateOnly>($"""SELECT {LocalTime.Day("now()")} AS "Value" """).SingleAsync(ct);

    public async Task<int> WeekStartDayAsync(CancellationToken ct = default)
    {
        var value = await db.Database.SqlQuery<string>($"""
            SELECT trim(both '"' from value::text) AS "Value" FROM company_setting WHERE key = 'planning.week_start_day'
            """).ToListAsync(ct);
        return value.Count > 0 && int.TryParse(value[0], out var d) && d is >= 1 and <= 7 ? d : 7;
    }

    public async Task<string> LocaleAsync(Guid userId, CancellationToken ct = default) =>
        (await db.Database.SqlQuery<string>($"""SELECT locale AS "Value" FROM app_user WHERE id = {userId}""").ToListAsync(ct)).FirstOrDefault() ?? "en";

    public async Task<IReadOnlyList<DayCount>> VisitsAsync(Guid[] users, DateOnly from, DateOnly to, CancellationToken ct = default) =>
        await db.Database.SqlQueryRaw<DayCount>($$"""
            WITH done AS (
                SELECT v.id, v.rep_id, {{VisitDay}} AS day FROM visit v LEFT JOIN plan_item i ON i.id = v.plan_item_id
                WHERE v.status = 'completed' AND v.doctor_id IS NOT NULL),
            credit AS (
                SELECT d.rep_id AS user_id, d.id, d.day FROM done d
                UNION
                SELECT p.user_id, d.id, d.day FROM done d JOIN visit_participant p ON p.visit_id = d.id)
            SELECT user_id AS "UserId", day AS "Day", count(*)::int AS "Visits" FROM credit
            WHERE user_id = ANY({0}) AND day BETWEEN {1} AND {2} GROUP BY user_id, day
            """, users, from, to).ToListAsync(ct);

    public async Task<IReadOnlyList<DefaultTarget>> DefaultsAsync(Guid[] users, CancellationToken ct = default) =>
        await db.Database.SqlQuery<DefaultTarget>($"""
            SELECT user_id AS "UserId", effective_from AS "EffectiveFrom", visits_per_day AS "VisitsPerDay" FROM core_rate_target_default WHERE user_id = ANY({users})
            """).ToListAsync(ct);

    public async Task<IReadOnlyList<DayCount>> OverridesAsync(Guid[] users, DateOnly from, DateOnly to, CancellationToken ct = default) =>
        await db.Database.SqlQuery<DayCount>($"""
            SELECT user_id AS "UserId", day AS "Day", visits AS "Visits" FROM core_rate_target_day WHERE user_id = ANY({users}) AND day BETWEEN {from} AND {to}
            """).ToListAsync(ct);

    public async Task<IReadOnlyList<OffDay>> OffDaysAsync(Guid[] users, DateOnly from, DateOnly to, CancellationToken ct = default) =>
        await db.Database.SqlQuery<OffDay>($"""
            SELECT p.rep_id AS "UserId", d.day AS "Day" FROM plan_day d
            JOIN weekly_plan p ON p.id = d.plan_id JOIN plan_day_type t ON t.code = d.day_type
            WHERE p.status IN ('submitted', 'approved') AND NOT t.allows_visits AND p.rep_id = ANY({users}) AND d.day BETWEEN {from} AND {to}
            """).ToListAsync(ct);

    private async Task WriteAsync(FormattableString sql, AuditRecord audit, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlAsync(sql, ct);
        db.AuditLog.Add(EfAdminStore.ToRow(audit));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public Task SetDefaultAsync(Guid userId, DateOnly effectiveFrom, int visits, Guid by, AuditRecord audit, CancellationToken ct = default) =>
        WriteAsync($"""
            INSERT INTO core_rate_target_default (user_id, effective_from, visits_per_day, set_by) VALUES ({userId}, {effectiveFrom}, {visits}, {by})
            ON CONFLICT (user_id, effective_from) DO UPDATE SET visits_per_day = excluded.visits_per_day, set_by = excluded.set_by
            """, audit, ct);

    public Task SetDayAsync(Guid userId, DateOnly day, int? visits, Guid by, AuditRecord audit, CancellationToken ct = default) =>
        WriteAsync(visits is { } v
            ? (FormattableString)$"""
                INSERT INTO core_rate_target_day (user_id, day, visits, set_by) VALUES ({userId}, {day}, {v}, {by})
                ON CONFLICT (user_id, day) DO UPDATE SET visits = excluded.visits, set_by = excluded.set_by
                """
            : $"DELETE FROM core_rate_target_day WHERE user_id = {userId} AND day = {day}", audit, ct);
}
