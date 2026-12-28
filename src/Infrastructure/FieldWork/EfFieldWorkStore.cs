using AxilRep.Application.Admin;
using AxilRep.Application.FieldWork;
using AxilRep.Infrastructure.Admin;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Infrastructure.FieldWork;

public sealed class EfFieldWorkStore(AxilDbContext db) : IFieldWorkStore
{
    private const string ReqSelect = """
        SELECT r.id AS "Id", r.doctor_id AS "DoctorId", d.full_name AS "DoctorName", r.rep_id AS "RepId", u.full_name AS "RepName", r.visit_id AS "VisitId", r.kind AS "Kind", r.details AS "Details",
               r.status AS "Status", r.resolved_by AS "ResolvedBy", r.resolved_at AS "ResolvedAt", r.response AS "Response", r.created_at AS "CreatedAt"
        FROM doctor_request r JOIN doctor d ON d.id = r.doctor_id JOIN app_user u ON u.id = r.rep_id
        """;
    private const string JointSelect = """
        SELECT j.id AS "Id", j.manager_id AS "ManagerId", m.full_name AS "ManagerName", j.requested_by AS "RequestedBy", q.full_name AS "RequestedByName", j.plan_item_id AS "PlanItemId",
               j.visit_id AS "VisitId", j.status AS "Status", j.note AS "Note", j.decided_at AS "DecidedAt", j.created_at AS "CreatedAt"
        FROM joint_visit j JOIN app_user m ON m.id = j.manager_id JOIN app_user q ON q.id = j.requested_by
        """;
    private const string RemSelect = """SELECT id AS "Id", doctor_id AS "DoctorId", visit_id AS "VisitId", remind_at AS "RemindAt", text AS "Text", done_at AS "DoneAt", notified_at AS "NotifiedAt", created_at AS "CreatedAt" FROM reminder""";

    // ---- lookups
    public async Task<UserBrief?> UserAsync(Guid id, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQuery<UserBrief>($"""SELECT id AS "Id", full_name AS "Name", is_active AS "Active", locale AS "Locale" FROM app_user WHERE id = {id}""").ToListAsync(ct);
        return rows.Count == 0 ? null : rows[0];
    }

    public async Task<IReadOnlyList<Guid>> RepAreasAsync(Guid repId, CancellationToken ct = default) =>
        await db.Database.SqlQuery<Guid>($"""SELECT area_id AS "Value" FROM rep_area WHERE rep_id = {repId} AND ended_at IS NULL""").ToListAsync(ct);

    public async Task<bool> DoctorAssignedToAsync(Guid repId, Guid doctorId, CancellationToken ct = default) =>
        await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM doctor_assignment WHERE rep_id = {repId} AND doctor_id = {doctorId} AND ended_at IS NULL""").SingleAsync(ct) > 0;

    public async Task<VisitRef?> VisitAsync(Guid id, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQuery<VisitRef>($"""SELECT id AS "Id", rep_id AS "RepId", status AS "Status" FROM visit WHERE id = {id}""").ToListAsync(ct);
        return rows.Count == 0 ? null : rows[0];
    }

    public async Task<bool> PlanItemOwnedAsync(Guid repId, Guid planItemId, CancellationToken ct = default) =>
        await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM plan_item i JOIN weekly_plan p ON p.id = i.plan_id WHERE i.id = {planItemId} AND p.rep_id = {repId} AND i.cancelled_at IS NULL""").SingleAsync(ct) > 0;

    // ---- requests
    public async Task<Guid> CreateRequestAsync(Guid repId, RaiseRequest r, AuditRecord audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var id = Guid.NewGuid();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO doctor_request (id, doctor_id, rep_id, visit_id, kind, details, client_request_id)
            VALUES ({id}, {r.DoctorId}, {repId}, {r.VisitId}, {r.Kind}, {r.Details}, {r.ClientRequestId})
            """, ct);
        db.AuditLog.Add(EfAdminStore.ToRow(audit with { EntityId = id.ToString() }));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return id;
    }

    public async Task<DoctorRequestView?> GetRequestAsync(Guid id, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQueryRaw<DoctorRequestView>(ReqSelect + " WHERE r.id = {0}", id).ToListAsync(ct);
        return rows.Count == 0 ? null : rows[0];
    }

    public async Task<Guid?> RequestByClientIdAsync(Guid clientId, Guid repId, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQuery<Guid>($"""SELECT id AS "Value" FROM doctor_request WHERE client_request_id = {clientId} AND rep_id = {repId}""").ToListAsync(ct);
        return rows.Count == 0 ? null : rows[0];
    }

    public async Task<RequestPage> ListRequestsAsync(RequestQuery q, RequestFilter f, CancellationToken ct = default)
    {
        var areas = f.Areas?.ToArray() ?? [];
        var allAreas = f.Areas is null;   // global scope, or a rep reading only their own (OnlyRep set)
        const string where = """
            WHERE ({0}::text IS NULL OR r.status = {0}) AND ({1}::uuid IS NULL OR r.rep_id = {1}) AND ({2}::uuid IS NULL OR r.rep_id = {2})
              AND ({3} OR EXISTS (SELECT 1 FROM rep_area ra WHERE ra.rep_id = r.rep_id AND ra.ended_at IS NULL AND ra.area_id = ANY({4})))
            """;
        object?[] p = [q.Status, q.RepId, f.OnlyRep, allAreas, areas];
        var total = (await db.Database.SqlQueryRaw<int>("""SELECT count(*)::int AS "Value" FROM doctor_request r """ + " " + where, p).SingleAsync(ct));
        var items = await db.Database.SqlQueryRaw<DoctorRequestView>(ReqSelect + " " + where, p).OrderByDescending(x => x.CreatedAt).Skip(q.Skip).Take(q.Take).ToListAsync(ct);
        return new RequestPage(items, total);
    }

    public async Task<RequestOutcome> ResolveRequestAsync(Guid id, bool resolve, Guid by, string? response, AuditRecord audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var status = resolve ? "resolved" : "declined";
        var n = await db.Database.ExecuteSqlAsync($"""
            UPDATE doctor_request SET status = {status}, resolved_by = {by}, resolved_at = now(), response = {response}, updated_at = now() WHERE id = {id} AND status = 'open'
            """, ct);
        if (n == 0)
        {
            var exists = await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM doctor_request WHERE id = {id}""").SingleAsync(ct) > 0;
            return exists ? RequestOutcome.NotOpen : RequestOutcome.NotFound;
        }
        db.AuditLog.Add(EfAdminStore.ToRow(audit)); await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return RequestOutcome.Ok;
    }

    // ---- reminders
    public async Task<Guid> CreateReminderAsync(Guid userId, ReminderInput r, CancellationToken ct = default)
    {
        var id = Guid.NewGuid();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO reminder (id, user_id, doctor_id, visit_id, remind_at, text, client_reminder_id)
            VALUES ({id}, {userId}, {r.DoctorId}, {r.VisitId}, {r.RemindAt}, {r.Text}, {r.ClientReminderId})
            """, ct);
        return id;
    }

    public async Task<ReminderView?> GetReminderAsync(Guid id, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQueryRaw<ReminderView>(RemSelect + " WHERE id = {0}", id).ToListAsync(ct);
        return rows.Count == 0 ? null : rows[0];
    }

    public async Task<Guid?> ReminderByClientIdAsync(Guid clientId, Guid userId, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQuery<Guid>($"""SELECT id AS "Value" FROM reminder WHERE client_reminder_id = {clientId} AND user_id = {userId}""").ToListAsync(ct);
        return rows.Count == 0 ? null : rows[0];
    }

    public async Task<IReadOnlyList<ReminderView>> RemindersAsync(Guid userId, DateTimeOffset? from, DateTimeOffset? to, bool includeDone, CancellationToken ct = default) =>
        await db.Database.SqlQueryRaw<ReminderView>(RemSelect + " WHERE user_id = {0} AND ({1}::timestamptz IS NULL OR remind_at >= {1}) AND ({2}::timestamptz IS NULL OR remind_at < {2}) AND ({3} OR done_at IS NULL) ORDER BY remind_at LIMIT 500",
            userId, from, to, includeDone).ToListAsync(ct);

    public async Task<bool> MarkReminderDoneAsync(Guid id, Guid userId, CancellationToken ct = default) =>
        await db.Database.ExecuteSqlAsync($"""UPDATE reminder SET done_at = coalesce(done_at, now()) WHERE id = {id} AND user_id = {userId}""", ct) > 0;

    public async Task<bool> DeleteReminderAsync(Guid id, Guid userId, CancellationToken ct = default) =>
        await db.Database.ExecuteSqlAsync($"""DELETE FROM reminder WHERE id = {id} AND user_id = {userId}""", ct) > 0;

    public async Task<IReadOnlyList<DueReminder>> DueRemindersAsync(DateTimeOffset now, int take, CancellationToken ct = default) =>
        await db.Database.SqlQuery<DueReminder>($"""
            SELECT r.id AS "Id", r.user_id AS "UserId", r.text AS "Text", u.locale AS "Locale" FROM reminder r JOIN app_user u ON u.id = r.user_id
            WHERE r.remind_at <= {now} AND r.done_at IS NULL AND r.notified_at IS NULL ORDER BY r.remind_at LIMIT {take}
            """).ToListAsync(ct);

    public async Task<bool> MarkReminderNotifiedAsync(Guid id, DateTimeOffset now, CancellationToken ct = default) =>
        await db.Database.ExecuteSqlAsync($"""UPDATE reminder SET notified_at = {now} WHERE id = {id} AND notified_at IS NULL""", ct) > 0;

    // ---- joint visits
    public async Task<Guid?> CreateJointAsync(Guid repId, JointVisitInput i, AuditRecord audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var id = Guid.NewGuid();
        try
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO joint_visit (id, manager_id, requested_by, plan_item_id, visit_id, note) VALUES ({id}, {i.ManagerId}, {repId}, {i.PlanItemId}, {i.VisitId}, {i.Note})
                """, ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or PostgresException || ex.InnerException is PostgresException { SqlState: "23505" })
        {
            if ((ex as PostgresException ?? ex.InnerException as PostgresException)?.SqlState == "23505") return null;
            throw;
        }
        db.AuditLog.Add(EfAdminStore.ToRow(audit with { EntityId = id.ToString() }));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return id;
    }

    public async Task<JointVisitView?> GetJointAsync(Guid id, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQueryRaw<JointVisitView>(JointSelect + " WHERE j.id = {0}", id).ToListAsync(ct);
        return rows.Count == 0 ? null : rows[0];
    }

    public async Task<IReadOnlyList<JointVisitView>> ListJointAsync(Guid userId, bool asManager, string? status, CancellationToken ct = default) =>
        await db.Database.SqlQueryRaw<JointVisitView>(JointSelect + " WHERE (CASE WHEN {1} THEN j.manager_id ELSE j.requested_by END) = {0} AND j.source = 'rep_request' AND ({2}::text IS NULL OR j.status = {2}) ORDER BY j.created_at DESC LIMIT 200",
            userId, asManager, status).ToListAsync(ct);

    public async Task<JointOutcome> SetJointStatusAsync(Guid id, string from, string to, AuditRecord audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var decided = to is "accepted" or "declined";
        int n;
        try
        {
            n = await db.Database.ExecuteSqlAsync($"""
                UPDATE joint_visit SET status = {to}, decided_at = CASE WHEN {decided} THEN now() ELSE decided_at END, updated_at = now() WHERE id = {id} AND status = {from}
                """, ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation) { return JointOutcome.Refused; }
        if (n == 0)
        {
            var exists = await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM joint_visit WHERE id = {id}""").SingleAsync(ct) > 0;
            return exists ? JointOutcome.WrongStatus : JointOutcome.NotFound;
        }
        db.AuditLog.Add(EfAdminStore.ToRow(audit)); await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return JointOutcome.Ok;
    }

    public async Task<bool> IsBelowAsync(Guid userId, Guid managerId, CancellationToken ct = default) =>
        await db.Database.SqlQuery<bool>($"""SELECT is_below({userId}, {managerId}) AS "Value" """).SingleAsync(ct);

    public async Task<IReadOnlyList<UserBrief>> OthersOnVisitAsync(Guid jointId, Guid except, CancellationToken ct = default) =>
        await db.Database.SqlQuery<UserBrief>($"""
            SELECT u.id AS "Id", u.full_name AS "Name", u.is_active AS "Active", u.locale AS "Locale"
            FROM joint_visit me
            JOIN joint_visit o ON o.status IN ('accepted', 'done') AND (o.plan_item_id = me.plan_item_id OR o.visit_id = me.visit_id)
            JOIN app_user u ON u.id = o.manager_id
            WHERE me.id = {jointId} AND o.manager_id <> {except}
            """).ToListAsync(ct);

    // ---- joint visits as the manager's desk shows them
    private static readonly string DeskSelect = $"""
        SELECT j.id AS "Id", j.requested_by AS "RepId", q.full_name AS "RepName", coalesce(d.full_name, ph.name, '') AS "DoctorName",
               coalesce(j.requested_for, ((pi.day + coalesce(pi.visit_time, time '09:00')) AT TIME ZONE {LocalTime.Zone}), v.created_at, j.created_at) AS "RequestedFor",
               j.note AS "Reason", CASE j.status WHEN 'requested' THEN 'pending' WHEN 'accepted' THEN 'confirmed' ELSE j.status END AS "Status", j.proposed_for AS "ProposedFor"
        FROM joint_visit j JOIN app_user q ON q.id = j.requested_by
        LEFT JOIN plan_item pi ON pi.id = j.plan_item_id LEFT JOIN visit v ON v.id = j.visit_id
        LEFT JOIN doctor d ON d.id = coalesce(pi.doctor_id, v.doctor_id) LEFT JOIN pharmacy ph ON ph.id = coalesce(pi.pharmacy_id, v.pharmacy_id)
        """;

    public async Task<JointDeskPage> JointDeskAsync(Guid managerId, string? status, int skip, int take, CancellationToken ct = default)
    {
        var total = await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM joint_visit WHERE manager_id = {managerId} AND source = 'rep_request' AND ({status}::text IS NULL OR status = {status})""").SingleAsync(ct);
#pragma warning disable EF1003 // DeskSelect is a constant; values are parameters
        var rows = await db.Database.SqlQueryRaw<JointDeskItem>(DeskSelect + """
             WHERE j.manager_id = {0} AND j.source = 'rep_request' AND ({1}::text IS NULL OR j.status = {1}) ORDER BY (j.status = 'requested') DESC, j.created_at DESC, j.id OFFSET {2} LIMIT {3}
            """, managerId, (object?)status ?? DBNull.Value, skip, take).ToListAsync(ct);
#pragma warning restore EF1003
        return new JointDeskPage(rows, total);
    }

    public async Task<JointDeskItem?> JointDeskItemAsync(Guid id, CancellationToken ct = default)
    {
#pragma warning disable EF1003 // DeskSelect is a constant; values are parameters
        var rows = await db.Database.SqlQueryRaw<JointDeskItem>(DeskSelect + " WHERE j.id = {0}", id).ToListAsync(ct);
#pragma warning restore EF1003
        return rows.Count == 0 ? null : rows[0];
    }

    public async Task<JointOutcome> ProposeJointAsync(Guid id, DateTimeOffset at, AuditRecord audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var n = await db.Database.ExecuteSqlAsync($"UPDATE joint_visit SET proposed_for = {at}, updated_at = now() WHERE id = {id} AND status = 'requested'", ct);
        if (n == 0)
        {
            var exists = await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM joint_visit WHERE id = {id}""").SingleAsync(ct) > 0;
            return exists ? JointOutcome.WrongStatus : JointOutcome.NotFound;
        }
        db.AuditLog.Add(EfAdminStore.ToRow(audit)); await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return JointOutcome.Ok;
    }

    // ---- ratings
    public async Task<IReadOnlyList<Guid>> PresentedProductsAsync(Guid visitId, CancellationToken ct = default) =>
        await db.Database.SqlQuery<Guid>($"""SELECT product_id AS "Value" FROM visit_sample WHERE visit_id = {visitId}""").ToListAsync(ct);

    public async Task<int> CountProductsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default)
    {
        var arr = ids.ToArray();
        return await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM product WHERE id = ANY({arr})""").SingleAsync(ct);
    }

    public async Task<bool> SetRatingsAsync(Guid visitId, IReadOnlyList<RatingInput> items, AuditRecord audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var status = (await db.Database.SqlQuery<string>($"""SELECT status AS "Value" FROM visit WHERE id = {visitId} FOR UPDATE""").ToListAsync(ct)).FirstOrDefault();
        if (status is null or "completed") return false;
        foreach (var i in items)
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO visit_product_rating (visit_id, product_id, rating, comment) VALUES ({visitId}, {i.ProductId}, {(short)i.Rating}, {i.Comment})
                ON CONFLICT (visit_id, product_id) DO UPDATE SET rating = EXCLUDED.rating, comment = EXCLUDED.comment
                """, ct);
        db.AuditLog.Add(EfAdminStore.ToRow(audit)); await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return true;
    }

    public async Task<IReadOnlyList<RatingView>> RatingsAsync(Guid visitId, CancellationToken ct = default) =>
        await db.Database.SqlQuery<RatingView>($"""
            SELECT r.product_id AS "ProductId", p.code AS "Code", p.name_en AS "NameEn", p.name_ar AS "NameAr", r.rating::int AS "Rating", r.comment AS "Comment"
            FROM visit_product_rating r JOIN product p ON p.id = r.product_id WHERE r.visit_id = {visitId} ORDER BY p.code
            """).ToListAsync(ct);
}
