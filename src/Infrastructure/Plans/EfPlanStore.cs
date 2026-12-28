using AxilRep.Application.Admin;
using AxilRep.Application.Plans;
using AxilRep.Infrastructure.Admin;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Infrastructure.Plans;

/// <summary>Weekly plans in PostgreSQL. Every write locks the plan row, changes what it should and writes its history and audit record in one transaction.</summary>
public sealed class EfPlanStore(AxilDbContext db) : IPlanStore
{
    private sealed class PlanRow
    {
        public Guid Id { get; set; }
        public Guid RepId { get; set; }
        public string RepName { get; set; } = "";
        public DateOnly WeekStart { get; set; }
        public string Status { get; set; } = "";
        public DateTimeOffset? SubmittedAt { get; set; }
        public Guid? DecidedBy { get; set; }
        public DateTimeOffset? DecidedAt { get; set; }
        public string? RejectReason { get; set; }
    }

    private sealed class DayRow { public DateOnly Day { get; set; } public string DayType { get; set; } = ""; public string? Note { get; set; } }

    private sealed class ItemRow
    {
        public Guid Id { get; set; }
        public DateOnly Day { get; set; }
        public string Time { get; set; } = "";
        public Guid? DoctorId { get; set; }
        public Guid? PharmacyId { get; set; }
        public string Name { get; set; } = "";
        public string? ClassCode { get; set; }
        public bool OutsideHours { get; set; }
        public string? OutsideReason { get; set; }
        public bool Done { get; set; }
        public string? CancelReason { get; set; }
        public string? ChangeReason { get; set; }
    }

    private sealed class EventRow
    {
        public Guid Id { get; set; }
        public string Event { get; set; } = "";
        public Guid? ActorId { get; set; }
        public string? ActorName { get; set; }
        public string? Reason { get; set; }
        public string? Details { get; set; }
        public DateTimeOffset At { get; set; }
    }

    private sealed class DoctorRow
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
        public string? ClassCode { get; set; }
        public int[]? VisitDays { get; set; }
        public string? VisitFrom { get; set; }
        public string? VisitTo { get; set; }
    }

    private sealed class SummaryRow
    {
        public Guid Id { get; set; }
        public Guid RepId { get; set; }
        public string RepName { get; set; } = "";
        public DateOnly WeekStart { get; set; }
        public string Status { get; set; } = "";
        public DateTimeOffset? SubmittedAt { get; set; }
        public int Visits { get; set; }
        public int OutsideHours { get; set; }
    }

    private static readonly PlanStats NoStats = new(0, 0, 0, 0, 0, 0);

    public async Task<PlanView?> GetAsync(Guid id, CancellationToken ct = default)
    {
        var p = (await db.Database.SqlQuery<PlanRow>($"""
            SELECT p.id AS "Id", p.rep_id AS "RepId", u.full_name AS "RepName", p.week_start AS "WeekStart", p.status AS "Status", p.submitted_at AS "SubmittedAt",
                   p.decided_by AS "DecidedBy", p.decided_at AS "DecidedAt", p.reject_reason AS "RejectReason"
            FROM weekly_plan p JOIN app_user u ON u.id = p.rep_id WHERE p.id = {id}
            """).ToListAsync(ct)).FirstOrDefault();
        if (p is null) return null;
        var days = await db.Database.SqlQuery<DayRow>($"""SELECT day AS "Day", day_type AS "DayType", note AS "Note" FROM plan_day WHERE plan_id = {id} ORDER BY day""").ToListAsync(ct);
        var items = await db.Database.SqlQuery<ItemRow>($"""
            SELECT i.id AS "Id", i.day AS "Day", to_char(i.visit_time, 'HH24:MI') AS "Time", i.doctor_id AS "DoctorId", i.pharmacy_id AS "PharmacyId",
                   COALESCE(d.full_name, ph.name) AS "Name", c.code AS "ClassCode", i.outside_hours AS "OutsideHours", i.outside_reason AS "OutsideReason",
                   EXISTS (SELECT 1 FROM visit v WHERE v.plan_item_id = i.id) AS "Done",
                   i.cancel_reason AS "CancelReason", i.change_reason AS "ChangeReason"
            FROM plan_item i
            LEFT JOIN doctor d ON d.id = i.doctor_id LEFT JOIN customer_class c ON c.id = d.class_id LEFT JOIN pharmacy ph ON ph.id = i.pharmacy_id
            WHERE i.plan_id = {id} ORDER BY i.day, i.visit_time, i.id
            """).ToListAsync(ct);
        var events = await db.Database.SqlQuery<EventRow>($"""
            SELECT e.id AS "Id", e.event AS "Event", e.actor_id AS "ActorId", u.full_name AS "ActorName", e.reason AS "Reason", e.details::text AS "Details", e.created_at AS "At"
            FROM plan_event e LEFT JOIN app_user u ON u.id = e.actor_id WHERE e.plan_id = {id} ORDER BY e.created_at, CASE e.event WHEN 'edited' THEN 1 WHEN 'approved' THEN 2 WHEN 'rejected' THEN 2 ELSE 0 END, e.id
            """).ToListAsync(ct);
        var people = await EfJoinStore.ParticipantsAsync(db, items.Select(i => i.Id).ToArray(), ct);
        return new PlanView(p.Id, p.RepId, p.RepName, p.WeekStart, p.Status, p.SubmittedAt, p.DecidedBy, p.DecidedAt, p.RejectReason,
            days.Select(d => new PlanDayView(d.Day, d.DayType, d.Note,
                items.Where(i => i.Day == d.Day).Select(i => new PlanItemView(i.Id, i.Day, i.Time, i.DoctorId, i.PharmacyId, i.Name, i.ClassCode, i.OutsideHours, i.OutsideReason, people[i.Id].ToList(), i.Done, i.CancelReason, i.ChangeReason)).ToList())).ToList(),
            NoStats, events.Select(e => new PlanEventView(e.Id, e.Event, e.ActorId, e.ActorName, e.Reason, e.Details, e.At)).ToList());
    }

    public async Task<Guid?> FindAsync(Guid repId, DateOnly weekStart, CancellationToken ct = default) =>
        (await db.Database.SqlQuery<Guid>($"""SELECT id AS "Value" FROM weekly_plan WHERE rep_id = {repId} AND week_start = {weekStart}""").ToListAsync(ct)).Select(x => (Guid?)x).FirstOrDefault();

    public async Task<PlanPage> ListAsync(PlanQuery q, PlanFilter filter, CancellationToken ct = default)
    {
        var hasStatus = q.Status is not null; var status = q.Status ?? "";
        var hasRep = q.RepId is not null; var rep = q.RepId ?? Guid.Empty;
        var hasWeek = q.WeekStart is not null; var week = q.WeekStart ?? default;
        var onlyRep = filter.OnlyRep is not null; var only = filter.OnlyRep ?? Guid.Empty;
        var allAreas = filter.Areas is null; var areas = (filter.Areas ?? []).ToArray();
        var viewer = filter.Viewer ?? Guid.Empty; var allManagers = filter.AllManagers;
        var total = await db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM weekly_plan p
            WHERE (NOT {hasStatus} OR p.status = {status}) AND (NOT {hasRep} OR p.rep_id = {rep}) AND (NOT {hasWeek} OR p.week_start = {week})
              AND (NOT {onlyRep} OR p.rep_id = {only})
              AND ({onlyRep} OR CASE WHEN is_field_manager(p.rep_id) THEN {allManagers} OR is_below(p.rep_id, {viewer})
                   ELSE {allAreas} OR is_below(p.rep_id, {viewer}) OR EXISTS (SELECT 1 FROM rep_area ra WHERE ra.rep_id = p.rep_id AND ra.ended_at IS NULL AND ra.area_id = ANY({areas})) END)
            """).SingleAsync(ct);
        var rows = await db.Database.SqlQuery<SummaryRow>($"""
            SELECT p.id AS "Id", p.rep_id AS "RepId", u.full_name AS "RepName", p.week_start AS "WeekStart", p.status AS "Status", p.submitted_at AS "SubmittedAt",
                   (SELECT count(*)::int FROM plan_item i WHERE i.plan_id = p.id AND i.cancelled_at IS NULL) AS "Visits",
                   (SELECT count(*)::int FROM plan_item i WHERE i.plan_id = p.id AND i.outside_hours AND i.cancelled_at IS NULL) AS "OutsideHours"
            FROM weekly_plan p JOIN app_user u ON u.id = p.rep_id
            WHERE (NOT {hasStatus} OR p.status = {status}) AND (NOT {hasRep} OR p.rep_id = {rep}) AND (NOT {hasWeek} OR p.week_start = {week})
              AND (NOT {onlyRep} OR p.rep_id = {only})
              AND ({onlyRep} OR CASE WHEN is_field_manager(p.rep_id) THEN {allManagers} OR is_below(p.rep_id, {viewer})
                   ELSE {allAreas} OR is_below(p.rep_id, {viewer}) OR EXISTS (SELECT 1 FROM rep_area ra WHERE ra.rep_id = p.rep_id AND ra.ended_at IS NULL AND ra.area_id = ANY({areas})) END)
            ORDER BY (p.status = 'submitted') DESC, p.week_start DESC, u.full_name, p.id
            OFFSET {q.Skip} LIMIT {q.Take}
            """).ToListAsync(ct);
        return new PlanPage(rows.Select(r => new PlanSummary(r.Id, r.RepId, r.RepName, r.WeekStart, r.Status, r.SubmittedAt, r.Visits, r.OutsideHours)).ToList(), total);
    }

    public async Task<IReadOnlyList<Guid>> RepAreasAsync(Guid repId, CancellationToken ct = default) =>
        await db.Database.SqlQuery<Guid>($"""SELECT area_id AS "Value" FROM rep_area WHERE rep_id = {repId} AND ended_at IS NULL""").ToListAsync(ct);

    public async Task<IReadOnlyList<DayTypeInfo>> DayTypesAsync(CancellationToken ct = default) =>
        await db.Database.SqlQuery<DayTypeInfo>($"""SELECT code AS "Code", name_en AS "NameEn", name_ar AS "NameAr", allows_visits AS "AllowsVisits" FROM plan_day_type ORDER BY sort_order, code""").ToListAsync(ct);

    public async Task<IReadOnlyList<PlanDoctor>> AssignedDoctorsAsync(Guid repId, CancellationToken ct = default) =>
        (await db.Database.SqlQuery<DoctorRow>($"""
            SELECT d.id AS "Id", d.full_name AS "Name", c.code AS "ClassCode", d.visit_days::int[] AS "VisitDays",
                   to_char(d.visit_from, 'HH24:MI') AS "VisitFrom", to_char(d.visit_to, 'HH24:MI') AS "VisitTo"
            FROM doctor_assignment a JOIN doctor d ON d.id = a.doctor_id AND d.active LEFT JOIN customer_class c ON c.id = d.class_id
            WHERE (a.rep_id = {repId} OR (is_field_manager({repId}) AND is_below(a.rep_id, {repId}))) AND a.ended_at IS NULL ORDER BY d.full_name, d.id
            """).ToListAsync(ct)).Select(d => new PlanDoctor(d.Id, d.Name, d.ClassCode, d.VisitDays, d.VisitFrom, d.VisitTo)).ToList();

    public async Task<IReadOnlyList<PlanPharmacy>> LinkedPharmaciesAsync(Guid repId, CancellationToken ct = default) =>
        await db.Database.SqlQuery<PlanPharmacy>($"""
            SELECT p.id AS "Id", p.system_code AS "SystemCode", p.name AS "Name" FROM rep_linked_pharmacy l JOIN pharmacy p ON p.id = l.pharmacy_id AND p.active
            WHERE l.rep_id = {repId} ORDER BY p.name, p.id
            """).ToListAsync(ct);

    public async Task<int> ClassADoctorsAsync(Guid repId, CancellationToken ct = default) =>
        await db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM doctor_assignment a JOIN doctor d ON d.id = a.doctor_id AND d.active JOIN customer_class c ON c.id = d.class_id
            WHERE (a.rep_id = {repId} OR (is_field_manager({repId}) AND is_below(a.rep_id, {repId}))) AND a.ended_at IS NULL AND upper(c.code) = 'A'
            """).SingleAsync(ct);

    private async Task WriteEventAsync(Guid planId, string ev, Guid? actor, string? reason, string? details, CancellationToken ct) =>
        await db.Database.ExecuteSqlAsync($"INSERT INTO plan_event (plan_id, event, actor_id, reason, details) VALUES ({planId}, {ev}, {actor}, {reason}, CAST({details} AS jsonb))", ct);

    private sealed class KeptRow { public Guid Id { get; set; } public DateOnly Day { get; set; } public Guid? DoctorId { get; set; } public Guid? PharmacyId { get; set; } }

    /// <summary>Writes the plan's new content. A visit that has people on it or was already made keeps its row (matched by day and place), so they stay with it;
    /// every other visit is removed and written again. Removing a joined visit releases its people (a database trigger).</summary>
    private async Task ReplaceContentAsync(Guid planId, IReadOnlyList<PlanDayRow> days, Guid by, CancellationToken ct)
    {
        var kept = await db.Database.SqlQuery<KeptRow>($"""
            SELECT i.id AS "Id", i.day AS "Day", i.doctor_id AS "DoctorId", i.pharmacy_id AS "PharmacyId" FROM plan_item i
            WHERE i.plan_id = {planId} AND i.cancelled_at IS NULL AND (EXISTS (SELECT 1 FROM visit v WHERE v.plan_item_id = i.id)
                  OR EXISTS (SELECT 1 FROM joint_visit j WHERE j.plan_item_id = i.id AND j.status IN ('requested', 'accepted', 'done')))
            """).ToListAsync(ct);
        var stay = kept.Where(k => days.Any(d => d.Day == k.Day && d.Items.Any(i => i.DoctorId == k.DoctorId && i.PharmacyId == k.PharmacyId))).ToList();
        var stayIds = stay.Select(k => k.Id).ToArray();
        await db.Database.ExecuteSqlAsync($"DELETE FROM plan_item WHERE plan_id = {planId} AND cancelled_at IS NULL AND NOT (id = ANY({stayIds}))", ct);
        var wanted = days.Select(d => d.Day).ToArray();
        await db.Database.ExecuteSqlAsync($"DELETE FROM plan_day d WHERE d.plan_id = {planId} AND NOT (d.day = ANY({wanted})) AND NOT EXISTS (SELECT 1 FROM plan_item i WHERE i.plan_id = d.plan_id AND i.day = d.day)", ct);
        foreach (var d in days)
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO plan_day (plan_id, day, day_type, note) VALUES ({planId}, {d.Day}, {d.DayType}, {d.Note})
                ON CONFLICT (plan_id, day) DO UPDATE SET day_type = EXCLUDED.day_type, note = EXCLUDED.note
                """, ct);
            foreach (var i in d.Items)
            {
                var time = TimeOnly.ParseExact(i.Time, "HH:mm", System.Globalization.CultureInfo.InvariantCulture);
                var same = stay.FirstOrDefault(k => k.Day == d.Day && k.DoctorId == i.DoctorId && k.PharmacyId == i.PharmacyId);
                if (same is not null)
                    await db.Database.ExecuteSqlAsync($"UPDATE plan_item SET visit_time = {time}, outside_hours = {i.OutsideHours}, outside_reason = {i.OutsideReason} WHERE id = {same.Id}", ct);
                else
                    await db.Database.ExecuteSqlAsync($"""
                        INSERT INTO plan_item (plan_id, day, visit_time, doctor_id, pharmacy_id, outside_hours, outside_reason, added_by)
                        VALUES ({planId}, {d.Day}, {time}, {i.DoctorId}, {i.PharmacyId}, {i.OutsideHours}, {i.OutsideReason}, {by})
                        """, ct);
            }
        }
    }

    public async Task<(PlanWrite Result, Guid PlanId)> SaveAsync(Guid repId, DateOnly weekStart, IReadOnlyList<PlanDayRow> days, Guid by, AuditRecord audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlAsync($"INSERT INTO weekly_plan (rep_id, week_start) VALUES ({repId}, {weekStart}) ON CONFLICT (rep_id, week_start) DO NOTHING", ct);
        var row = (await db.Database.SqlQuery<PlanRow>($"""
            SELECT p.id AS "Id", p.rep_id AS "RepId", '' AS "RepName", p.week_start AS "WeekStart", p.status AS "Status", p.submitted_at AS "SubmittedAt",
                   p.decided_by AS "DecidedBy", p.decided_at AS "DecidedAt", p.reject_reason AS "RejectReason"
            FROM weekly_plan p WHERE p.rep_id = {repId} AND p.week_start = {weekStart} FOR UPDATE
            """).ToListAsync(ct)).Single();
        if (row.Status is "submitted" or "approved") return (PlanWrite.Locked, row.Id);
        if (row.Status == "rejected")
        {
            await db.Database.ExecuteSqlAsync($"UPDATE weekly_plan SET status = 'draft', decided_by = NULL, decided_at = NULL, reject_reason = NULL WHERE id = {row.Id}", ct);
            await WriteEventAsync(row.Id, "reopened", by, null, null, ct);
        }
        try { await ReplaceContentAsync(row.Id, days, by, ct); }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation) { return (PlanWrite.Refused, row.Id); }
        db.AuditLog.Add(EfAdminStore.ToRow(audit with { EntityId = row.Id.ToString() }));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (PlanWrite.Ok, row.Id);
    }

    public async Task<PlanWrite> SubmitAsync(Guid planId, Guid by, AuditRecord audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // guarded: only a draft (or a plan sent back and edited) is sent; a repeat finds nothing to change
        var n = await db.Database.ExecuteSqlAsync($"""
            UPDATE weekly_plan SET status = 'submitted', submitted_at = now(), decided_by = NULL, decided_at = NULL, reject_reason = NULL
            WHERE id = {planId} AND status IN ('draft', 'rejected')
            """, ct);
        if (n == 0)
            return await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM weekly_plan WHERE id = {planId}""").SingleAsync(ct) == 0 ? PlanWrite.NotFound : PlanWrite.WrongStatus;
        await WriteEventAsync(planId, "submitted", by, null, null, ct);
        db.AuditLog.Add(EfAdminStore.ToRow(audit));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return PlanWrite.Ok;
    }

    public async Task<PlanWrite> DecideAsync(Guid planId, bool approve, Guid by, string? reason, string? detailsJson, IReadOnlyList<PlanDayRow>? replacement, AuditRecord audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var status = (await db.Database.SqlQuery<string>($"""SELECT status AS "Value" FROM weekly_plan WHERE id = {planId} FOR UPDATE""").ToListAsync(ct)).FirstOrDefault();
        if (status is null) return PlanWrite.NotFound;
        if (status != "submitted") return PlanWrite.WrongStatus;
        if (replacement is not null)
        {
            try { await ReplaceContentAsync(planId, replacement, by, ct); }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation) { return PlanWrite.Refused; }
            await WriteEventAsync(planId, "edited", by, null, detailsJson, ct);
        }
        var target = approve ? "approved" : "rejected";
        await db.Database.ExecuteSqlAsync($"UPDATE weekly_plan SET status = {target}, decided_by = {by}, decided_at = now(), reject_reason = {reason} WHERE id = {planId}", ct);
        await WriteEventAsync(planId, target, by, reason, null, ct);
        db.AuditLog.Add(EfAdminStore.ToRow(audit));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return PlanWrite.Ok;
    }

    public async Task<(Guid? UserId, string Locale)?> GetRepRecipientAsync(Guid repId, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQuery<string>($"""SELECT locale AS "Value" FROM app_user WHERE id = {repId}""").ToListAsync(ct);
        return rows.Count == 0 ? null : (repId, rows[0]);
    }

    public async Task<PlanPerson?> PersonAsync(Guid userId, CancellationToken ct = default) =>
        (await db.Database.SqlQuery<PlanPerson>($"""
            SELECT u.id AS "Id", u.full_name AS "Name", u.locale AS "Locale", u.manager_id AS "ManagerId", is_field_manager(u.id) AS "IsFieldManager",
                   EXISTS (SELECT 1 FROM user_role ur JOIN role r ON r.id = ur.role_id WHERE ur.user_id = u.id AND r.code = 'admin') AS "IsAdmin"
            FROM app_user u WHERE u.id = {userId}
            """).ToListAsync(ct)).SingleOrDefault();

    public async Task<bool> IsBelowAsync(Guid userId, Guid managerId, CancellationToken ct = default) =>
        await db.Database.SqlQuery<bool>($"""SELECT is_below({userId}, {managerId}) AS "Value" """).SingleAsync(ct);

    public async Task<IReadOnlyList<BusySlot>> JoinedSlotsAsync(Guid userId, DateOnly weekStart, CancellationToken ct = default)
    {
        var last = weekStart.AddDays(6);
        return await db.Database.SqlQuery<BusySlot>($"""
            SELECT i.day AS "Day", to_char(i.visit_time, 'HH24:MI') AS "Time" FROM joint_visit j JOIN plan_item i ON i.id = j.plan_item_id
            WHERE j.manager_id = {userId} AND j.status IN ('accepted', 'done') AND i.cancelled_at IS NULL AND i.day BETWEEN {weekStart} AND {last}
            """).ToListAsync(ct);
    }

    public async Task<bool> BusyAsync(Guid userId, DateOnly day, string time, Guid? exceptItem, CancellationToken ct = default)
    {
        var at = TimeOnly.ParseExact(time, "HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        return await db.Database.SqlQuery<bool>($"""SELECT manager_busy({userId}, {day}, {at}, {exceptItem}::uuid) AS "Value" """).SingleAsync(ct);
    }
}
