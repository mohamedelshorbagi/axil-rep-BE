using AxilRep.Application.Admin;
using AxilRep.Application.Deliveries;
using AxilRep.Application.Visits;
using AxilRep.Infrastructure.Admin;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Infrastructure.Deliveries;

public sealed class EfDeliveryStore(AxilDbContext db) : IDeliveryStore
{
    private const string Select = """
        SELECT a.id AS "Id", a.order_id AS "OrderId", o.order_no AS "OrderNo", o.pharmacy_id AS "PharmacyId", p.name AS "PharmacyName", p.area_id AS "AreaId",
               p.latitude AS "Latitude", p.longitude AS "Longitude", o.net_total AS "Net", a.assigned_to AS "AssignedTo", u.full_name AS "RepName", a.status AS "Status",
               a.assigned_at AS "AssignedAt", a.delivered_at AS "DeliveredAt",
               (SELECT count(*)::int FROM checkin c WHERE c.assignment_id = a.id) AS "CheckInCount",
               (SELECT count(*)::int FROM pod_photo f WHERE f.assignment_id = a.id) AS "PhotoCount",
               EXISTS (SELECT 1 FROM checkin c WHERE c.assignment_id = a.id AND (NOT c.within_zone OR c.mock_location)) AS "Flagged"
        FROM delivery_assignment a
        JOIN customer_order o ON o.id = a.order_id
        JOIN pharmacy p ON p.id = o.pharmacy_id
        JOIN app_user u ON u.id = a.assigned_to
        """;

    public async Task<decimal> RadiusAsync(CancellationToken ct = default)
    {
        var raw = (await db.Database.SqlQueryRaw<string>("SELECT value #>> '{{}}' AS \"Value\" FROM company_setting WHERE key = 'gps.sales_checkin_radius_m' AND jsonb_typeof(value) = 'number'").ToListAsync(ct)).FirstOrDefault();
        return decimal.TryParse(raw, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var r) && r > 0 ? r : 50m;
    }

    public async Task<decimal> MaxAccuracyAsync(CancellationToken ct = default)
    {
        var raw = (await db.Database.SqlQueryRaw<string>("SELECT value #>> '{{}}' AS \"Value\" FROM company_setting WHERE key = 'gps.max_accuracy_m' AND jsonb_typeof(value) = 'number'").ToListAsync(ct)).FirstOrDefault();
        return decimal.TryParse(raw, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var r) && r > 0 ? r : CheckInZone.DefaultMaxAccuracyM;
    }

    public async Task<DeliveryView?> GetAsync(Guid id, CancellationToken ct = default) =>
        (await db.Database.SqlQueryRaw<DeliveryView>(Select + " WHERE a.id = {0}", id).ToListAsync(ct)).SingleOrDefault();

    public async Task<DeliveryPage> ListAsync(DeliveryQuery q, Guid? onlyRep, IReadOnlyList<Guid>? areas, CancellationToken ct = default)
    {
        var allAreas = areas is null || onlyRep is not null; var area = (areas ?? []).ToArray();
        var from = new DateTimeOffset((q.From ?? DateOnly.MinValue).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var to = new DateTimeOffset((q.To ?? DateOnly.MaxValue.AddDays(-1)).AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        const string where = """
             WHERE ({0} = false OR a.assigned_to = {1}) AND ({2} = false OR a.status = {3}) AND ({4} = false OR a.assigned_to = {5}) AND ({6} = false OR o.order_no = {7})
               AND ({8} = false OR a.assigned_at >= {9}) AND ({10} = false OR a.assigned_at < {11})
               AND ({12} = false OR EXISTS (SELECT 1 FROM checkin c WHERE c.assignment_id = a.id AND (NOT c.within_zone OR c.mock_location)))
               AND ({13} OR p.area_id = ANY({14}))
            """;
        object[] args = [onlyRep is not null, onlyRep ?? Guid.Empty, q.Status is not null, q.Status ?? "", q.RepId is not null, q.RepId ?? Guid.Empty, q.OrderNo is not null, q.OrderNo ?? 0L,
            q.From is not null, from, q.To is not null, to, q.FlaggedOnly, allAreas, area];
        var total = await db.Database.SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM delivery_assignment a JOIN customer_order o ON o.id = a.order_id JOIN pharmacy p ON p.id = o.pharmacy_id" + where, args).SingleAsync(ct);
        var items = await db.Database.SqlQueryRaw<DeliveryView>(Select + where + " ORDER BY a.assigned_at DESC LIMIT {15} OFFSET {16}", [.. args, q.Take, q.Skip]).ToListAsync(ct);
        return new DeliveryPage(items, total);
    }

    private const string CheckInSelect = """SELECT id AS "Id", latitude AS "Latitude", longitude AS "Longitude", accuracy_m AS "AccuracyM", distance_m AS "DistanceM", within_zone AS "WithinZone", reason AS "Reason", mock_location AS "MockLocation", device_time AS "DeviceTime", created_at AS "CreatedAt" FROM checkin""";

    public async Task<IReadOnlyList<CheckInView>> CheckInsAsync(Guid assignmentId, CancellationToken ct = default) =>
        await db.Database.SqlQueryRaw<CheckInView>(CheckInSelect + " WHERE assignment_id = {0} ORDER BY created_at", assignmentId).ToListAsync(ct);

    public async Task<CheckInView?> CheckInByClientIdAsync(Guid assignmentId, Guid clientCheckinId, CancellationToken ct = default) =>
        (await db.Database.SqlQueryRaw<CheckInView>(CheckInSelect + " WHERE assignment_id = {0} AND client_checkin_id = {1}", assignmentId, clientCheckinId).ToListAsync(ct)).SingleOrDefault();

    private static bool WrongState(PostgresException ex) => ex.SqlState == PostgresErrorCodes.CheckViolation;

    public async Task<(DeliveryWrite Outcome, CheckInView? CheckIn)> AddCheckInAsync(Guid assignmentId, Guid user, DeliveryCheckInInput i, decimal distance, bool within, string? reason, AuditRecord audit, CancellationToken ct = default)
    {
        var id = Guid.NewGuid();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO checkin (id, assignment_id, user_id, latitude, longitude, accuracy_m, distance_m, within_zone, reason, mock_location, device_time, client_checkin_id)
                VALUES ({id}, {assignmentId}, {user}, {i.Latitude}, {i.Longitude}, {i.AccuracyM}, {distance}, {within}, {reason}, {i.MockLocation}, {i.DeviceTime}, {i.ClientCheckinId})
                """, ct);
            await db.Database.ExecuteSqlAsync($"UPDATE delivery_assignment SET status = 'checked_in' WHERE id = {assignmentId} AND status = 'assigned'", ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation) { return (DeliveryWrite.Duplicate, null); }
        catch (PostgresException ex) when (WrongState(ex)) { return (DeliveryWrite.WrongState, null); }
        db.AuditLog.Add(EfAdminStore.ToRow(audit));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (DeliveryWrite.Ok, (await db.Database.SqlQueryRaw<CheckInView>(CheckInSelect + " WHERE id = {0}", id).ToListAsync(ct)).Single());
    }

    public async Task<IReadOnlyList<PhotoView>> PhotosAsync(Guid assignmentId, CancellationToken ct = default) =>
        await db.Database.SqlQuery<PhotoView>($"""SELECT id AS "Id", file_id AS "FileId", taken_at AS "TakenAt", latitude AS "Latitude", longitude AS "Longitude", created_at AS "CreatedAt" FROM pod_photo WHERE assignment_id = {assignmentId} ORDER BY created_at""").ToListAsync(ct);

    public async Task<bool> FileUsableAsync(Guid fileId, Guid user, CancellationToken ct = default) =>
        await db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM stored_file f
            WHERE f.id = {fileId} AND f.owner_type = 'delivery_pod' AND f.uploaded_by = {user} AND f.purged_at IS NULL AND NOT EXISTS (SELECT 1 FROM pod_photo p WHERE p.file_id = f.id)
            """).SingleAsync(ct) > 0;

    public async Task<(DeliveryWrite Outcome, PhotoView? Photo)> AddPhotoAsync(Guid assignmentId, Guid user, PhotoInput i, AuditRecord audit, CancellationToken ct = default)
    {
        var id = Guid.NewGuid();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            await db.Database.ExecuteSqlAsync($"INSERT INTO pod_photo (id, assignment_id, file_id, taken_at, latitude, longitude, created_by) VALUES ({id}, {assignmentId}, {i.FileId}, {i.TakenAt}, {i.Latitude}, {i.Longitude}, {user})", ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation) { return (DeliveryWrite.Duplicate, null); }
        catch (PostgresException ex) when (WrongState(ex)) { return (DeliveryWrite.WrongState, null); }
        db.AuditLog.Add(EfAdminStore.ToRow(audit));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (DeliveryWrite.Ok, (await db.Database.SqlQuery<PhotoView>($"""SELECT id AS "Id", file_id AS "FileId", taken_at AS "TakenAt", latitude AS "Latitude", longitude AS "Longitude", created_at AS "CreatedAt" FROM pod_photo WHERE id = {id}""").ToListAsync(ct)).Single());
    }

    private sealed class State { public string Status { get; set; } = ""; public Guid OrderId { get; set; } public Guid AssignedTo { get; set; } public Guid? ClientDeliveryId { get; set; } public string OrderStatus { get; set; } = ""; }

    public async Task<DeliverOutcome> DeliverAsync(Guid assignmentId, Guid user, Guid? clientDeliveryId, AuditRecord audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var s = (await db.Database.SqlQuery<State>($"""
            SELECT a.status AS "Status", a.order_id AS "OrderId", a.assigned_to AS "AssignedTo", a.client_delivery_id AS "ClientDeliveryId", o.status AS "OrderStatus"
            FROM delivery_assignment a JOIN customer_order o ON o.id = a.order_id WHERE a.id = {assignmentId} FOR UPDATE OF a, o
            """).ToListAsync(ct)).SingleOrDefault();
        if (s is null || s.AssignedTo != user) return DeliverOutcome.NotFound;
        if (s.Status == DeliveryStatus.Delivered) return DeliverOutcome.AlreadyDelivered;
        if (s.Status is not (DeliveryStatus.Assigned or DeliveryStatus.CheckedIn) || s.OrderStatus != "ontheway") return DeliverOutcome.WrongState;
        if (await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM checkin WHERE assignment_id = {assignmentId}""").SingleAsync(ct) == 0) return DeliverOutcome.NoCheckIn;
        if (await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM pod_photo WHERE assignment_id = {assignmentId}""").SingleAsync(ct) == 0) return DeliverOutcome.NoPhoto;
        try
        {
            await db.Database.ExecuteSqlAsync($"UPDATE delivery_assignment SET status = 'delivered', delivered_at = now(), client_delivery_id = {clientDeliveryId} WHERE id = {assignmentId}", ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation) { return DeliverOutcome.WrongState; }
        await db.Database.ExecuteSqlAsync($"UPDATE customer_order SET status = 'delivered' WHERE id = {s.OrderId} AND status = 'ontheway'", ct);
        await db.Database.ExecuteSqlAsync($"INSERT INTO order_status_history (order_id, from_status, to_status, changed_by, reason) VALUES ({s.OrderId}, 'ontheway', 'delivered', {user}, NULL)", ct);
        db.AuditLog.Add(EfAdminStore.ToRow(audit));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return DeliverOutcome.Delivered;
    }
}
