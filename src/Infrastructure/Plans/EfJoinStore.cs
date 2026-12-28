using AxilRep.Application.Admin;
using AxilRep.Application.Plans;
using AxilRep.Infrastructure.Admin;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Infrastructure.Plans;

/// <summary>Who takes part in planned visits (table joint_visit), and a manager's own visit without a position.</summary>
public sealed class EfJoinStore(AxilDbContext db) : IJoinStore
{
    private sealed class PersonRow { public Guid Key { get; set; } public Guid UserId { get; set; } public string Name { get; set; } = ""; }

    private sealed class VisitRow
    {
        public Guid ItemId { get; set; }
        public Guid PlanId { get; set; }
        public Guid OwnerId { get; set; }
        public string OwnerName { get; set; } = "";
        public string PlanStatus { get; set; } = "";
        public DateOnly Day { get; set; }
        public string Time { get; set; } = "";
        public Guid? DoctorId { get; set; }
        public Guid? PharmacyId { get; set; }
        public string Name { get; set; } = "";
        public bool Cancelled { get; set; }
        public Guid? VisitId { get; set; }
        public string? VisitStatus { get; set; }
    }

    private const string Select = """
        SELECT i.id AS "ItemId", p.id AS "PlanId", p.rep_id AS "OwnerId", u.full_name AS "OwnerName", p.status AS "PlanStatus", i.day AS "Day", to_char(i.visit_time, 'HH24:MI') AS "Time",
               i.doctor_id AS "DoctorId", i.pharmacy_id AS "PharmacyId", coalesce(d.full_name, ph.name) AS "Name", (i.cancelled_at IS NOT NULL) AS "Cancelled",
               v.id AS "VisitId", v.status AS "VisitStatus"
        FROM plan_item i
        JOIN weekly_plan p ON p.id = i.plan_id
        JOIN app_user u ON u.id = p.rep_id
        LEFT JOIN doctor d ON d.id = i.doctor_id
        LEFT JOIN pharmacy ph ON ph.id = i.pharmacy_id
        LEFT JOIN visit v ON v.plan_item_id = i.id
        """;

    /// <summary>The people on each planned visit, by plan item id, in the order they joined.</summary>
    internal static async Task<ILookup<Guid, VisitParticipant>> ParticipantsAsync(AxilDbContext db, Guid[] itemIds, CancellationToken ct) =>
        (await db.Database.SqlQuery<PersonRow>($"""
            SELECT j.plan_item_id AS "Key", j.manager_id AS "UserId", u.full_name AS "Name" FROM joint_visit j JOIN app_user u ON u.id = j.manager_id
            WHERE j.plan_item_id = ANY({itemIds}) AND j.status IN ('accepted', 'done') ORDER BY j.decided_at, j.id
            """).ToListAsync(ct)).ToLookup(r => r.Key, r => new VisitParticipant(r.UserId, r.Name));

    private async Task<IReadOnlyList<PlannedVisit>> MapAsync(IReadOnlyList<VisitRow> rows, CancellationToken ct)
    {
        var people = await ParticipantsAsync(db, rows.Select(r => r.ItemId).ToArray(), ct);
        return rows.Select(r => new PlannedVisit(r.ItemId, r.PlanId, r.OwnerId, r.OwnerName, r.PlanStatus, r.Day, r.Time, r.DoctorId, r.PharmacyId, r.Name,
            r.Cancelled, r.VisitId, r.VisitStatus, people[r.ItemId].ToList())).ToList();
    }

    public async Task<PlannedVisit?> ItemAsync(Guid itemId, CancellationToken ct = default) =>
        (await MapAsync(await db.Database.SqlQueryRaw<VisitRow>(Select + " WHERE i.id = {0}", itemId).ToListAsync(ct), ct)).SingleOrDefault();

    public async Task<IReadOnlyList<PlannedVisit>> TeamAsync(Guid managerId, DateOnly weekStart, CancellationToken ct = default) =>
        await MapAsync(await db.Database.SqlQueryRaw<VisitRow>(Select + """
             WHERE p.week_start = {1} AND p.status IN ('submitted', 'approved') AND i.cancelled_at IS NULL AND is_below(p.rep_id, {0})
             ORDER BY i.day, i.visit_time, u.full_name, i.id
            """, managerId, weekStart).ToListAsync(ct), ct);

    /// <summary>Runs a change and its audit record in one transaction; a rule the database refuses comes back as its message.</summary>
    private async Task<JoinWrite> WriteAsync(Func<Task<bool>> change, AuditRecord audit, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            if (!await change()) return new JoinWrite(false);
        }
        // a rule raised by a trigger has a readable message and no constraint name
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation && ex.ConstraintName is null) { return new JoinWrite(false, ex.MessageText); }
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.CheckViolation or PostgresErrorCodes.UniqueViolation) { return new JoinWrite(false); }
        db.AuditLog.Add(EfAdminStore.ToRow(audit));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return JoinWrite.Done;
    }

    public Task<JoinWrite> JoinAsync(Guid itemId, Guid managerId, Guid ownerId, AuditRecord audit, CancellationToken ct = default) =>
        WriteAsync(async () =>
        {
            var accepted = await db.Database.ExecuteSqlAsync($"""
                UPDATE joint_visit SET status = 'accepted', decided_at = now() WHERE plan_item_id = {itemId} AND manager_id = {managerId} AND status = 'requested'
                """, ct);
            if (accepted == 0)
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO joint_visit (manager_id, requested_by, plan_item_id, status, decided_at, source)
                    VALUES ({managerId}, {ownerId}, {itemId}, 'accepted', now(), 'manager_join')
                    """, ct);
            return true;
        }, audit, ct);

    public Task<JoinWrite> LeaveAsync(Guid itemId, Guid managerId, AuditRecord audit, CancellationToken ct = default) =>
        WriteAsync(async () => await db.Database.ExecuteSqlAsync($"""
            UPDATE joint_visit SET status = 'left' WHERE plan_item_id = {itemId} AND manager_id = {managerId} AND status = 'accepted'
            """, ct) > 0, audit, ct);

    public Task<JoinWrite> CompleteOwnAsync(Guid itemId, Guid ownerId, Guid doctorId, AuditRecord audit, CancellationToken ct = default) =>
        WriteAsync(async () =>
        {
            var id = Guid.NewGuid();
            var clientId = Guid.NewGuid();
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO visit (id, rep_id, doctor_id, plan_item_id, client_visit_id, check_in_method) VALUES ({id}, {ownerId}, {doctorId}, {itemId}, {clientId}, 'manual')
                """, ct);
            await db.Database.ExecuteSqlAsync($"UPDATE visit SET status = 'completed', completed_at = now() WHERE id = {id}", ct);
            return true;
        }, audit, ct);
}
