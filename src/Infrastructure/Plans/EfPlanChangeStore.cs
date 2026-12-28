using System.Globalization;
using AxilRep.Application.Admin;
using AxilRep.Application.Plans;
using AxilRep.Infrastructure.Admin;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Infrastructure.Plans;

/// <summary>Moving and cancelling a planned visit. The database keeps an approved plan locked against everything else.</summary>
public sealed class EfPlanChangeStore(AxilDbContext db) : IPlanChangeStore
{
    private sealed class Row
    {
        public DateOnly WeekStart { get; set; }
        public Guid? ApprovedBy { get; set; }
        public string? DayType { get; set; }
        public bool DayAllowsVisits { get; set; }
        public bool SamePlaceThatDay { get; set; }
    }

    public async Task<PlanChangeContext> ContextAsync(Guid itemId, DateOnly newDay, CancellationToken ct = default)
    {
        var r = await db.Database.SqlQuery<Row>($"""
            SELECT p.week_start AS "WeekStart", CASE WHEN p.status = 'approved' THEN p.decided_by END AS "ApprovedBy", d.day_type AS "DayType", coalesce(t.allows_visits, true) AS "DayAllowsVisits",
                   EXISTS (SELECT 1 FROM plan_item o WHERE o.plan_id = i.plan_id AND o.id <> i.id AND o.day = {newDay} AND o.cancelled_at IS NULL
                           AND o.doctor_id IS NOT DISTINCT FROM i.doctor_id AND o.pharmacy_id IS NOT DISTINCT FROM i.pharmacy_id) AS "SamePlaceThatDay"
            FROM plan_item i JOIN weekly_plan p ON p.id = i.plan_id
            LEFT JOIN plan_day d ON d.plan_id = i.plan_id AND d.day = {newDay}
            LEFT JOIN plan_day_type t ON t.code = d.day_type
            WHERE i.id = {itemId}
            """).SingleAsync(ct);
        return new PlanChangeContext(r.WeekStart, r.ApprovedBy, r.DayType, r.DayAllowsVisits, r.SamePlaceThatDay);
    }

    private async Task<JoinWrite> WriteAsync(Func<Task> change, Guid planId, string ev, Guid by, string reason, AuditRecord audit, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            await change();
            await db.Database.ExecuteSqlAsync($"INSERT INTO plan_event (plan_id, event, actor_id, reason) VALUES ({planId}, {ev}, {by}, {reason})", ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation && ex.ConstraintName is null) { return new JoinWrite(false, ex.MessageText); }
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.CheckViolation or PostgresErrorCodes.UniqueViolation) { return new JoinWrite(false); }
        db.AuditLog.Add(EfAdminStore.ToRow(audit));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return JoinWrite.Done;
    }

    public Task<JoinWrite> MoveAsync(Guid itemId, Guid planId, DateOnly day, string time, bool outsideHours, string reason, Guid by, AuditRecord audit, CancellationToken ct = default)
    {
        var at = TimeOnly.ParseExact(time, "HH:mm", CultureInfo.InvariantCulture);
        var outsideReason = outsideHours ? reason : null;
        return WriteAsync(async () =>
        {
            // a day without a row yet becomes a field day
            await db.Database.ExecuteSqlAsync($"INSERT INTO plan_day (plan_id, day, day_type) VALUES ({planId}, {day}, 'field') ON CONFLICT (plan_id, day) DO NOTHING", ct);
            await db.Database.ExecuteSqlAsync($"""
                UPDATE plan_item SET day = {day}, visit_time = {at}, outside_hours = {outsideHours}, outside_reason = {outsideReason}, change_reason = {reason} WHERE id = {itemId}
                """, ct);
        }, planId, "visit_moved", by, reason, audit, ct);
    }

    public Task<JoinWrite> CancelAsync(Guid itemId, Guid planId, string reason, Guid by, AuditRecord audit, CancellationToken ct = default) =>
        WriteAsync(() => db.Database.ExecuteSqlAsync($"UPDATE plan_item SET cancelled_at = now(), cancelled_by = {by}, cancel_reason = {reason} WHERE id = {itemId}", ct),
            planId, "visit_cancelled", by, reason, audit, ct);
}
