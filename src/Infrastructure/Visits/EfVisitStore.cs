using AxilRep.Application.Admin;
using AxilRep.Application.Plans;
using AxilRep.Application.Visits;
using AxilRep.Infrastructure.Admin;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Infrastructure.Visits;

public sealed class EfVisitStore(AxilDbContext db) : IVisitStore
{
    private const string VisitSelect = """
        SELECT v.id AS "Id", v.rep_id AS "RepId", u.full_name AS "RepName", v.doctor_id AS "DoctorId", d.full_name AS "DoctorName", v.pharmacy_id AS "PharmacyId", p.name AS "PharmacyName",
               coalesce(d.area_id, p.area_id) AS "AreaId", v.plan_item_id AS "PlanItemId", v.status AS "Status", v.latitude AS "Latitude", v.longitude AS "Longitude", v.accuracy_m AS "AccuracyM",
               v.distance_m AS "DistanceM", v.within_zone AS "WithinZone", v.reason AS "Reason", v.mock_location AS "MockLocation", v.device_time AS "DeviceTime", v.created_at AS "CreatedAt",
               v.completed_at AS "CompletedAt", v.signature_file_id AS "SignatureFileId", v.check_in_method AS "CheckInMethod"
        FROM visit v
        JOIN app_user u ON u.id = v.rep_id
        LEFT JOIN doctor d ON d.id = v.doctor_id
        LEFT JOIN pharmacy p ON p.id = v.pharmacy_id
        """;

    private sealed class Row
    {
        public Guid Id { get; set; }
        public Guid RepId { get; set; }
        public string RepName { get; set; } = "";
        public Guid? DoctorId { get; set; }
        public string? DoctorName { get; set; }
        public Guid? PharmacyId { get; set; }
        public string? PharmacyName { get; set; }
        public Guid? AreaId { get; set; }
        public Guid? PlanItemId { get; set; }
        public string Status { get; set; } = "";
        public decimal? Latitude { get; set; }
        public decimal? Longitude { get; set; }
        public decimal? AccuracyM { get; set; }
        public decimal? DistanceM { get; set; }
        public bool? WithinZone { get; set; }
        public string? Reason { get; set; }
        public bool MockLocation { get; set; }
        public DateTimeOffset? DeviceTime { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset? CompletedAt { get; set; }
        public Guid? SignatureFileId { get; set; }
        public string CheckInMethod { get; set; } = "";
    }

    private sealed class PersonRow { public Guid Key { get; set; } public Guid UserId { get; set; } public string Name { get; set; } = ""; }

    /// <summary>Runs a visit query and adds who took part in each visit besides its owner.</summary>
    private async Task<List<VisitView>> ViewsAsync(string sql, object[] args, CancellationToken ct)
    {
        var rows = await db.Database.SqlQueryRaw<Row>(sql, args).ToListAsync(ct);
        var ids = rows.Select(r => r.Id).ToArray();
        var people = (await db.Database.SqlQuery<PersonRow>($"""
            SELECT j.visit_id AS "Key", j.manager_id AS "UserId", u.full_name AS "Name" FROM joint_visit j JOIN app_user u ON u.id = j.manager_id
            WHERE j.visit_id = ANY({ids}) AND j.status IN ('accepted', 'done') ORDER BY j.decided_at, j.id
            """).ToListAsync(ct)).ToLookup(p => p.Key, p => new VisitParticipant(p.UserId, p.Name));
        return rows.Select(r => new VisitView(r.Id, r.RepId, r.RepName, r.DoctorId, r.DoctorName, r.PharmacyId, r.PharmacyName, r.AreaId, r.PlanItemId, r.Status, r.Latitude, r.Longitude, r.AccuracyM,
            r.DistanceM, r.WithinZone, r.Reason, r.MockLocation, r.DeviceTime, r.CreatedAt, r.CompletedAt, r.SignatureFileId, r.CheckInMethod, people[r.Id].ToList())).ToList();
    }

    public async Task<decimal> RadiusAsync(CancellationToken ct = default)
    {
        var raw = (await db.Database.SqlQueryRaw<string>("SELECT value #>> '{{}}' AS \"Value\" FROM company_setting WHERE key = 'gps.medical_visit_radius_m' AND jsonb_typeof(value) = 'number'").ToListAsync(ct)).FirstOrDefault();
        return decimal.TryParse(raw, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var r) && r > 0 ? r : 200m;
    }

    public async Task<decimal> MaxAccuracyAsync(CancellationToken ct = default)
    {
        var raw = (await db.Database.SqlQueryRaw<string>("SELECT value #>> '{{}}' AS \"Value\" FROM company_setting WHERE key = 'gps.max_accuracy_m' AND jsonb_typeof(value) = 'number'").ToListAsync(ct)).FirstOrDefault();
        return decimal.TryParse(raw, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var r) && r > 0 ? r : CheckInZone.DefaultMaxAccuracyM;
    }

    public async Task<VisitPlace?> DoctorAsync(Guid id, CancellationToken ct = default) =>
        (await db.Database.SqlQuery<VisitPlace>($"""SELECT id AS "Id", area_id AS "AreaId", latitude AS "Latitude", longitude AS "Longitude", active AS "Active" FROM doctor WHERE id = {id}""").ToListAsync(ct)).SingleOrDefault();

    public async Task<VisitPlace?> PharmacyAsync(Guid id, CancellationToken ct = default) =>
        (await db.Database.SqlQuery<VisitPlace>($"""SELECT id AS "Id", area_id AS "AreaId", latitude AS "Latitude", longitude AS "Longitude", true AS "Active" FROM pharmacy WHERE id = {id}""").ToListAsync(ct)).SingleOrDefault();

    public async Task<bool> RepHasDoctorAsync(Guid rep, Guid doctorId, CancellationToken ct = default) =>
        await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM doctor_assignment WHERE rep_id = {rep} AND doctor_id = {doctorId} AND ended_at IS NULL""").SingleAsync(ct) > 0;

    public async Task<bool> RepMayWorkWithPharmacyAsync(Guid rep, Guid pharmacyId, CancellationToken ct = default) =>
        await db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM pharmacy p WHERE p.id = {pharmacyId} AND (
                EXISTS (SELECT 1 FROM rep_area ra WHERE ra.rep_id = {rep} AND ra.ended_at IS NULL AND ra.area_id = p.area_id)
                OR EXISTS (SELECT 1 FROM doctor_pharmacy dp JOIN doctor_assignment a ON a.doctor_id = dp.doctor_id AND a.ended_at IS NULL WHERE dp.pharmacy_id = p.id AND a.rep_id = {rep}))
            """).SingleAsync(ct) > 0;

    private sealed class PlanItemRow { public Guid? DoctorId { get; set; } public Guid? PharmacyId { get; set; } public bool Visited { get; set; } }

    public async Task<PlanItemCheck> PlanItemAsync(Guid planItemId, Guid rep, Guid? doctorId, Guid? pharmacyId, CancellationToken ct = default)
    {
        var row = (await db.Database.SqlQuery<PlanItemRow>($"""
            SELECT i.doctor_id AS "DoctorId", i.pharmacy_id AS "PharmacyId", EXISTS (SELECT 1 FROM visit v WHERE v.plan_item_id = i.id) AS "Visited"
            FROM plan_item i JOIN weekly_plan w ON w.id = i.plan_id WHERE i.id = {planItemId} AND w.rep_id = {rep} AND i.cancelled_at IS NULL
            """).ToListAsync(ct)).SingleOrDefault();
        if (row is null) return PlanItemCheck.NotFound;
        if (row.DoctorId != doctorId || row.PharmacyId != pharmacyId) return PlanItemCheck.WrongPlace;
        return row.Visited ? PlanItemCheck.AlreadyVisited : PlanItemCheck.Ok;
    }

    public async Task<VisitView?> ByClientIdAsync(Guid clientVisitId, CancellationToken ct = default) =>
        (await ViewsAsync(VisitSelect + " WHERE v.client_visit_id = {0}", [clientVisitId], ct)).SingleOrDefault();

    public async Task<VisitView?> GetAsync(Guid id, CancellationToken ct = default) =>
        (await ViewsAsync(VisitSelect + " WHERE v.id = {0}", [id], ct)).SingleOrDefault();

    public async Task<bool> CreateAsync(Guid id, Guid rep, CheckInInput i, decimal? distance, bool withinZone, string? reason, AuditRecord audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO visit (id, rep_id, doctor_id, pharmacy_id, plan_item_id, client_visit_id, latitude, longitude, accuracy_m, distance_m, within_zone, reason, mock_location, device_time)
                VALUES ({id}, {rep}, {i.DoctorId}, {i.PharmacyId}, {i.PlanItemId}, {i.ClientVisitId}, {i.Latitude}, {i.Longitude}, {i.AccuracyM}, {distance}, {withinZone}, {reason}, {i.MockLocation}, {i.DeviceTime})
                """, ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation) { return false; }
        db.AuditLog.Add(EfAdminStore.ToRow(audit));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<VisitPage> ListAsync(VisitQuery q, Guid? onlyRep, IReadOnlyList<Guid>? areas, CancellationToken ct = default)
    {
        var hasStatus = q.Status is not null; var hasRep = q.RepId is not null; var hasDoc = q.DoctorId is not null; var hasPh = q.PharmacyId is not null;
        var hasFrom = q.From is not null; var hasTo = q.To is not null;
        var from = q.From ?? DateOnly.MinValue; var to = (q.To ?? DateOnly.MaxValue.AddDays(-1)).AddDays(1);
        var allAreas = areas is null; var area = (areas ?? []).ToArray();
        var rep = onlyRep ?? Guid.Empty; var hasOnly = onlyRep is not null;
        const string where = """
             WHERE ({0} = false OR v.rep_id = {1}) AND ({2} = false OR v.status = {3}) AND ({4} = false OR v.rep_id = {5})
               AND ({6} = false OR v.doctor_id = {7}) AND ({8} = false OR v.pharmacy_id = {9})
               AND ({10} = false OR v.created_at >= {11}) AND ({12} = false OR v.created_at < {13})
               AND ({14} = false OR NOT v.within_zone OR v.mock_location)
               AND ({15} OR coalesce(d.area_id, p.area_id) = ANY({16}))
            """;
        object[] args = [hasOnly, rep, hasStatus, q.Status ?? "", hasRep, q.RepId ?? Guid.Empty, hasDoc, q.DoctorId ?? Guid.Empty, hasPh, q.PharmacyId ?? Guid.Empty,
            hasFrom, new DateTimeOffset(from.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), hasTo, new DateTimeOffset(to.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), q.FlaggedOnly, allAreas || hasOnly, area];
        var total = await db.Database.SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM visit v LEFT JOIN doctor d ON d.id = v.doctor_id LEFT JOIN pharmacy p ON p.id = v.pharmacy_id" + where, args).SingleAsync(ct);
        var items = await ViewsAsync(VisitSelect + where + " ORDER BY v.created_at DESC LIMIT {17} OFFSET {18}", [.. args, q.Take, q.Skip], ct);
        return new VisitPage(items, total);
    }

    public async Task<ReportView?> ReportAsync(Guid visitId, CancellationToken ct = default) =>
        (await db.Database.SqlQuery<ReportView>($"""SELECT visit_id AS "VisitId", notes AS "Notes", next_action AS "NextAction", next_visit_date AS "NextVisitDate" FROM visit_report WHERE visit_id = {visitId}""").ToListAsync(ct)).SingleOrDefault();

    private static bool Locked(PostgresException ex) => ex.SqlState == PostgresErrorCodes.CheckViolation && ex.MessageText.Contains("locked", StringComparison.OrdinalIgnoreCase);

    public async Task<VisitWrite> SaveReportAsync(Guid visitId, ReportInput r, AuditRecord audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO visit_report (visit_id, notes, next_action, next_visit_date) VALUES ({visitId}, {r.Notes}, {r.NextAction}, {r.NextVisitDate})
                ON CONFLICT (visit_id) DO UPDATE SET notes = EXCLUDED.notes, next_action = EXCLUDED.next_action, next_visit_date = EXCLUDED.next_visit_date
                """, ct);
        }
        catch (PostgresException ex) when (Locked(ex)) { return VisitWrite.Locked; }
        db.AuditLog.Add(EfAdminStore.ToRow(audit));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return VisitWrite.Ok;
    }

    public async Task<IReadOnlyList<SampleLineView>> SamplesAsync(Guid visitId, CancellationToken ct = default) =>
        await db.Database.SqlQuery<SampleLineView>($"""
            SELECT s.id AS "Id", s.product_id AS "ProductId", p.code AS "Code", p.name_en AS "NameEn", p.name_ar AS "NameAr", s.units AS "Units"
            FROM visit_sample s JOIN product p ON p.id = s.product_id WHERE s.visit_id = {visitId} ORDER BY p.code
            """).ToListAsync(ct);

    public async Task<VisitWrite> AddSamplesAsync(Guid visitId, Guid rep, IReadOnlyList<SampleLineInput> items, Guid by, AuditRecord audit, CancellationToken ct = default)
    {
        var ids = items.Select(i => i.ProductId).ToArray();
        if (await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM product WHERE id = ANY({ids})""").SingleAsync(ct) != ids.Length) return VisitWrite.UnknownProduct;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            foreach (var i in items)
            {
                var lineId = Guid.NewGuid();
                await db.Database.ExecuteSqlAsync($"INSERT INTO visit_sample (id, visit_id, product_id, units) VALUES ({lineId}, {visitId}, {i.ProductId}, {i.Units})", ct);
                var negative = -i.Units;
                await db.Database.ExecuteSqlAsync($"INSERT INTO sample_movement (rep_id, product_id, type, units, visit_sample_id, user_id) VALUES ({rep}, {i.ProductId}, 'visit', {negative}, {lineId}, {by})", ct);
            }
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation) { return VisitWrite.Duplicate; }
        catch (PostgresException ex) when (Locked(ex)) { return VisitWrite.Locked; }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation) { return VisitWrite.WouldGoBelowZero; }
        db.AuditLog.Add(EfAdminStore.ToRow(audit));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return VisitWrite.Ok;
    }

    private const string NoteSelect = """SELECT id AS "Id", visit_id AS "VisitId", file_id AS "FileId", duration_s AS "DurationS", transcript AS "Transcript", created_at AS "CreatedAt" FROM visit_voice_note""";

    public async Task<IReadOnlyList<VoiceNoteView>> VoiceNotesAsync(Guid visitId, CancellationToken ct = default) =>
        await db.Database.SqlQueryRaw<VoiceNoteView>(NoteSelect + " WHERE visit_id = {0} ORDER BY created_at", visitId).ToListAsync(ct);

    public async Task<bool> FileUsableAsync(Guid fileId, string ownerType, Guid rep, CancellationToken ct = default) =>
        await db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM stored_file f
            WHERE f.id = {fileId} AND f.owner_type = {ownerType} AND f.uploaded_by = {rep} AND f.purged_at IS NULL
              AND NOT EXISTS (SELECT 1 FROM visit_voice_note n WHERE n.file_id = f.id) AND NOT EXISTS (SELECT 1 FROM visit v WHERE v.signature_file_id = f.id)
            """).SingleAsync(ct) > 0;

    public async Task<VoiceNoteView?> VoiceNoteByClientIdAsync(Guid visitId, Guid clientNoteId, CancellationToken ct = default) =>
        (await db.Database.SqlQueryRaw<VoiceNoteView>(NoteSelect + " WHERE visit_id = {0} AND client_note_id = {1}", visitId, clientNoteId).ToListAsync(ct)).SingleOrDefault();

    public async Task<(VisitWrite Outcome, VoiceNoteView? Note)> AddVoiceNoteAsync(Guid visitId, VoiceNoteInput i, AuditRecord audit, CancellationToken ct = default)
    {
        var id = Guid.NewGuid();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            await db.Database.ExecuteSqlAsync($"INSERT INTO visit_voice_note (id, visit_id, file_id, duration_s, client_note_id) VALUES ({id}, {visitId}, {i.FileId}, {i.DurationS}, {i.ClientNoteId})", ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation) { return (VisitWrite.Duplicate, null); }
        db.AuditLog.Add(EfAdminStore.ToRow(audit));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (VisitWrite.Ok, (await db.Database.SqlQueryRaw<VoiceNoteView>(NoteSelect + " WHERE id = {0}", id).ToListAsync(ct)).Single());
    }

    public async Task<VisitWrite> CompleteAsync(Guid visitId, Guid? signatureFileId, AuditRecord audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            var n = await db.Database.ExecuteSqlAsync($"UPDATE visit SET status = 'completed', completed_at = now(), signature_file_id = {signatureFileId} WHERE id = {visitId} AND status = 'checked_in'", ct);
            if (n == 0) return VisitWrite.NotFound;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation) { return VisitWrite.Duplicate; }
        db.AuditLog.Add(EfAdminStore.ToRow(audit));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return VisitWrite.Ok;
    }

    private sealed record SlideRow(Guid DeckId, string Title, int VersionNo, int? SlideCount, int SlideNo, int Seconds);

    public async Task<IReadOnlyList<VisitPresentation>> PresentationsAsync(Guid visitId, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQuery<SlideRow>($"""
            SELECT d.id AS "DeckId", d.title AS "Title", dv.version_no AS "VersionNo", dv.slide_count AS "SlideCount", e.slide_no AS "SlideNo", sum(e.seconds)::int AS "Seconds"
            FROM slide_usage_event e JOIN deck_version dv ON dv.id = e.deck_version_id JOIN deck d ON d.id = dv.deck_id
            WHERE e.visit_id = {visitId}
            GROUP BY d.id, d.title, dv.id, dv.version_no, dv.slide_count, e.slide_no
            ORDER BY min(e.shown_at), d.id, dv.version_no, e.slide_no
            """).ToListAsync(ct);
        return rows.GroupBy(r => (r.DeckId, r.Title, r.VersionNo, r.SlideCount))
            .Select(g => new VisitPresentation(g.Key.DeckId, g.Key.Title, g.Key.VersionNo, g.Key.SlideCount, g.OrderBy(r => r.SlideNo).Select(r => new SlideTime(r.SlideNo, r.Seconds)).ToList()))
            .ToList();
    }
}
