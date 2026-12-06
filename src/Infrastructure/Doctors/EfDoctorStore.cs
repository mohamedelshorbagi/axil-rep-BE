using AxilRep.Application.Admin;
using AxilRep.Application.Doctors;
using AxilRep.Infrastructure.Admin;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AxilRep.Infrastructure.Doctors;

/// <summary>Doctors, pharmacy links, rep assignment (history kept) and rep territories in PostgreSQL. Each write is one transaction with its audit record.</summary>
public sealed class EfDoctorStore(AxilDbContext db) : IDoctorStore
{
    private sealed class Row
    {
        public Guid Id { get; set; }
        public string? Code { get; set; }
        public string FullName { get; set; } = "";
        public string? Title { get; set; }
        public Guid? SpecialtyId { get; set; }
        public Guid? ClassId { get; set; }
        public Guid? AreaId { get; set; }
        public string? Phone { get; set; }
        public string? ClinicAddress { get; set; }
        public decimal? Latitude { get; set; }
        public decimal? Longitude { get; set; }
        public int? PatientsPerWeek { get; set; }
        public bool IsPrescriber { get; set; }
        public int[]? VisitDays { get; set; }
        public string? VisitFrom { get; set; }
        public string? VisitTo { get; set; }
        public bool Active { get; set; }
        public Guid? RepId { get; set; }
        public string? RepName { get; set; }
        public int PharmacyCount { get; set; }
    }

    private sealed class PharmacyRow
    {
        public Guid PharmacyId { get; set; }
        public string SystemCode { get; set; } = "";
        public string Name { get; set; } = "";
        public bool AppRegistered { get; set; }
        public Guid? AreaId { get; set; }
    }

    private sealed class HistoryRow
    {
        public Guid Id { get; set; }
        public Guid RepId { get; set; }
        public string RepName { get; set; } = "";
        public DateTimeOffset AssignedAt { get; set; }
        public Guid? AssignedBy { get; set; }
        public DateTimeOffset? EndedAt { get; set; }
        public string? Reason { get; set; }
    }

    private static DoctorView ToView(Row r) => new(r.Id, r.Code, r.FullName, r.Title, r.SpecialtyId, r.ClassId, r.AreaId, r.Phone, r.ClinicAddress, r.Latitude, r.Longitude,
        r.PatientsPerWeek, r.IsPrescriber, r.VisitDays, r.VisitFrom, r.VisitTo, r.Active, r.RepId, r.RepName, r.PharmacyCount);

    private static string Like(string? s) => s is null ? "" : "%" + s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";

    public async Task<DoctorPage> ListAsync(DoctorQuery q, DoctorFilter f, CancellationToken ct = default)
    {
        var hasSearch = q.Search is not null; var like = Like(q.Search);
        var allAreas = f.Areas is null; var areas = (f.Areas ?? []).ToArray();
        var hasOnly = f.OnlyRep is not null; var only = f.OnlyRep ?? Guid.Empty;
        var hasArea = q.AreaId is not null; var area = q.AreaId ?? Guid.Empty;
        var hasSpec = q.SpecialtyId is not null; var spec = q.SpecialtyId ?? Guid.Empty;
        var hasClass = q.ClassId is not null; var cls = q.ClassId ?? Guid.Empty;
        var hasRep = q.RepId is not null; var rep = q.RepId ?? Guid.Empty;
        var inactive = q.IncludeInactive; var unassigned = q.Unassigned;
        var total = await db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM doctor d
            LEFT JOIN doctor_assignment a ON a.doctor_id = d.id AND a.ended_at IS NULL
            WHERE (d.active OR {inactive}) AND ({allAreas} OR d.area_id = ANY({areas})) AND (NOT {hasOnly} OR a.rep_id = {only})
              AND (NOT {hasSearch} OR d.full_name ILIKE {like} OR d.code ILIKE {like} OR d.phone ILIKE {like})
              AND (NOT {hasArea} OR d.area_id = {area}) AND (NOT {hasSpec} OR d.specialty_id = {spec}) AND (NOT {hasClass} OR d.class_id = {cls})
              AND (NOT {hasRep} OR a.rep_id = {rep}) AND (NOT {unassigned} OR a.rep_id IS NULL)
            """).SingleAsync(ct);
        var rows = await db.Database.SqlQuery<Row>($"""
            SELECT d.id AS "Id", d.code AS "Code", d.full_name AS "FullName", d.title AS "Title", d.specialty_id AS "SpecialtyId", d.class_id AS "ClassId", d.area_id AS "AreaId",
                   d.phone AS "Phone", d.clinic_address AS "ClinicAddress", d.latitude AS "Latitude", d.longitude AS "Longitude", d.patients_per_week AS "PatientsPerWeek",
                   d.is_prescriber AS "IsPrescriber", d.visit_days::int[] AS "VisitDays", to_char(d.visit_from, 'HH24:MI') AS "VisitFrom", to_char(d.visit_to, 'HH24:MI') AS "VisitTo",
                   d.active AS "Active", a.rep_id AS "RepId", u.full_name AS "RepName", (SELECT count(*)::int FROM doctor_pharmacy p WHERE p.doctor_id = d.id) AS "PharmacyCount"
            FROM doctor d
            LEFT JOIN doctor_assignment a ON a.doctor_id = d.id AND a.ended_at IS NULL
            LEFT JOIN app_user u ON u.id = a.rep_id
            WHERE (d.active OR {inactive}) AND ({allAreas} OR d.area_id = ANY({areas})) AND (NOT {hasOnly} OR a.rep_id = {only})
              AND (NOT {hasSearch} OR d.full_name ILIKE {like} OR d.code ILIKE {like} OR d.phone ILIKE {like})
              AND (NOT {hasArea} OR d.area_id = {area}) AND (NOT {hasSpec} OR d.specialty_id = {spec}) AND (NOT {hasClass} OR d.class_id = {cls})
              AND (NOT {hasRep} OR a.rep_id = {rep}) AND (NOT {unassigned} OR a.rep_id IS NULL)
            ORDER BY lower(d.full_name), d.id OFFSET {q.Skip} LIMIT {q.Take}
            """).ToListAsync(ct);
        return new DoctorPage(rows.Select(ToView).ToList(), total);
    }

    public async Task<DoctorView?> GetAsync(Guid id, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQuery<Row>($"""
            SELECT d.id AS "Id", d.code AS "Code", d.full_name AS "FullName", d.title AS "Title", d.specialty_id AS "SpecialtyId", d.class_id AS "ClassId", d.area_id AS "AreaId",
                   d.phone AS "Phone", d.clinic_address AS "ClinicAddress", d.latitude AS "Latitude", d.longitude AS "Longitude", d.patients_per_week AS "PatientsPerWeek",
                   d.is_prescriber AS "IsPrescriber", d.visit_days::int[] AS "VisitDays", to_char(d.visit_from, 'HH24:MI') AS "VisitFrom", to_char(d.visit_to, 'HH24:MI') AS "VisitTo",
                   d.active AS "Active", a.rep_id AS "RepId", u.full_name AS "RepName", (SELECT count(*)::int FROM doctor_pharmacy p WHERE p.doctor_id = d.id) AS "PharmacyCount"
            FROM doctor d
            LEFT JOIN doctor_assignment a ON a.doctor_id = d.id AND a.ended_at IS NULL
            LEFT JOIN app_user u ON u.id = a.rep_id
            WHERE d.id = {id}
            """).ToListAsync(ct);
        return rows.Count == 0 ? null : ToView(rows[0]);
    }

    public async Task<bool> CodeTakenAsync(string code, Guid? exceptId, CancellationToken ct = default)
    {
        var except = exceptId ?? Guid.Empty;
        return await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM doctor WHERE code = {code} AND id <> {except}""").SingleAsync(ct) > 0;
    }

    public async Task<string?> MissingReferenceAsync(Guid? specialtyId, Guid? classId, Guid? areaId, CancellationToken ct = default)
    {
        async Task<bool> Exists(string sql, Guid id) => (await db.Database.SqlQueryRaw<int>(sql, id).ToListAsync(ct)).Count > 0;
        if (specialtyId is { } s && !await Exists("""SELECT 1 AS "Value" FROM specialty WHERE id = {0}""", s)) return "specialty";
        if (classId is { } c && !await Exists("""SELECT 1 AS "Value" FROM customer_class WHERE id = {0} AND kind = 'doctor'""", c)) return "class";
        if (areaId is { } a && !await Exists("""SELECT 1 AS "Value" FROM area WHERE id = {0}""", a)) return "area";
        return null;
    }

    public async Task<Guid> CreateAsync(DoctorInput i, Guid? by, AuditRecord audit, CancellationToken ct = default)
    {
        var id = Guid.NewGuid();
        var days = i.VisitDays?.ToArray();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO doctor (id, code, full_name, title, specialty_id, class_id, area_id, phone, clinic_address, latitude, longitude, patients_per_week, is_prescriber,
                                visit_days, visit_from, visit_to, active, added_by)
            VALUES ({id}, {i.Code}, {i.FullName}, {i.Title}, {i.SpecialtyId}, {i.ClassId}, {i.AreaId}, {i.Phone}, {i.ClinicAddress}, {i.Latitude}, {i.Longitude}, {i.PatientsPerWeek}, {i.IsPrescriber},
                    {days}::smallint[], {i.VisitFrom}::time, {i.VisitTo}::time, {i.Active}, {by})
            """, ct);
        db.AuditLog.Add(EfAdminStore.ToRow(audit with { EntityId = id.ToString() }));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return id;
    }

    public async Task UpdateAsync(Guid id, DoctorInput i, AuditRecord audit, CancellationToken ct = default)
    {
        var days = i.VisitDays?.ToArray();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlAsync($"""
            UPDATE doctor SET code = {i.Code}, full_name = {i.FullName}, title = {i.Title}, specialty_id = {i.SpecialtyId}, class_id = {i.ClassId}, area_id = {i.AreaId},
                   phone = {i.Phone}, clinic_address = {i.ClinicAddress}, latitude = {i.Latitude}, longitude = {i.Longitude}, patients_per_week = {i.PatientsPerWeek},
                   is_prescriber = {i.IsPrescriber}, visit_days = {days}::smallint[], visit_from = {i.VisitFrom}::time, visit_to = {i.VisitTo}::time, active = {i.Active}
            WHERE id = {id}
            """, ct);
        db.AuditLog.Add(EfAdminStore.ToRow(audit));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<LinkedPharmacy>> PharmaciesAsync(Guid doctorId, CancellationToken ct = default) =>
        (await db.Database.SqlQuery<PharmacyRow>($"""
            SELECT p.id AS "PharmacyId", p.system_code AS "SystemCode", p.name AS "Name", p.app_registered AS "AppRegistered", p.area_id AS "AreaId"
            FROM doctor_pharmacy dp JOIN pharmacy p ON p.id = dp.pharmacy_id WHERE dp.doctor_id = {doctorId} ORDER BY p.name, p.id
            """).ToListAsync(ct)).Select(r => new LinkedPharmacy(r.PharmacyId, r.SystemCode, r.Name, r.AppRegistered, r.AreaId)).ToList();

    public async Task<bool> LinkAsync(Guid doctorId, Guid pharmacyId, Guid? by, AuditRecord audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var exists = await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM pharmacy WHERE id = {pharmacyId}""").SingleAsync(ct) > 0;
        if (!exists) return false;
        var added = await db.Database.ExecuteSqlAsync($"INSERT INTO doctor_pharmacy (doctor_id, pharmacy_id, linked_by) VALUES ({doctorId}, {pharmacyId}, {by}) ON CONFLICT DO NOTHING", ct);
        if (added > 0) { db.AuditLog.Add(EfAdminStore.ToRow(audit)); await db.SaveChangesAsync(ct); }
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task UnlinkAsync(Guid doctorId, Guid pharmacyId, AuditRecord audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var removed = await db.Database.ExecuteSqlAsync($"DELETE FROM doctor_pharmacy WHERE doctor_id = {doctorId} AND pharmacy_id = {pharmacyId}", ct);
        if (removed > 0) { db.AuditLog.Add(EfAdminStore.ToRow(audit)); await db.SaveChangesAsync(ct); }
        await tx.CommitAsync(ct);
    }

    public async Task<AssignOutcome> AssignAsync(Guid doctorId, Guid? repId, Guid? by, string? reason, AuditRecord audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // the doctor row is the lock: two people moving the same doctor take turns
        var locked = await db.Database.SqlQuery<Guid>($"""SELECT id AS "Value" FROM doctor WHERE id = {doctorId} FOR UPDATE""").ToListAsync(ct);
        if (locked.Count == 0) return AssignOutcome.DoctorNotFound;
        if (repId is { } r && await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM app_user WHERE id = {r} AND is_active""").SingleAsync(ct) == 0) return AssignOutcome.RepNotFound;
        var current = (await db.Database.SqlQuery<Guid>($"""SELECT rep_id AS "Value" FROM doctor_assignment WHERE doctor_id = {doctorId} AND ended_at IS NULL""").ToListAsync(ct)).Select(x => (Guid?)x).FirstOrDefault();
        if (current == repId) return AssignOutcome.Unchanged;
        if (current is not null)
            await db.Database.ExecuteSqlAsync($"UPDATE doctor_assignment SET ended_at = now(), ended_by = {by}, reason = {reason} WHERE doctor_id = {doctorId} AND ended_at IS NULL", ct);
        if (repId is { } rep)
            await db.Database.ExecuteSqlAsync($"INSERT INTO doctor_assignment (doctor_id, rep_id, assigned_by) VALUES ({doctorId}, {rep}, {by})", ct);
        db.AuditLog.Add(EfAdminStore.ToRow(audit));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return AssignOutcome.Changed;
    }

    public async Task<IReadOnlyList<AssignmentEntry>> HistoryAsync(Guid doctorId, CancellationToken ct = default) =>
        (await db.Database.SqlQuery<HistoryRow>($"""
            SELECT a.id AS "Id", a.rep_id AS "RepId", u.full_name AS "RepName", a.assigned_at AS "AssignedAt", a.assigned_by AS "AssignedBy", a.ended_at AS "EndedAt", a.reason AS "Reason"
            FROM doctor_assignment a JOIN app_user u ON u.id = a.rep_id WHERE a.doctor_id = {doctorId} ORDER BY a.assigned_at DESC, a.id
            """).ToListAsync(ct)).Select(r => new AssignmentEntry(r.Id, r.RepId, r.RepName, r.AssignedAt, r.AssignedBy, r.EndedAt, r.Reason)).ToList();

    public async Task<IReadOnlyList<RepOption>> ListRepsAsync(CancellationToken ct = default) =>
        await db.Database.SqlQuery<RepOption>($"""
            SELECT u.id AS "Id", u.full_name AS "FullName" FROM app_user u
            WHERE u.is_active AND EXISTS (SELECT 1 FROM user_role ur JOIN role r ON r.id = ur.role_id WHERE ur.user_id = u.id AND r.code = 'medical_rep')
            ORDER BY u.full_name, u.id
            """).ToListAsync(ct);

    public async Task<IReadOnlyList<PharmacyOption>> SearchPharmaciesAsync(string? search, IReadOnlyList<Guid>? areas, int take, CancellationToken ct = default)
    {
        var hasSearch = search is not null; var like = Like(search);
        var allAreas = areas is null; var list = (areas ?? []).ToArray();
        return await db.Database.SqlQuery<PharmacyOption>($"""
            SELECT p.id AS "Id", p.system_code AS "SystemCode", p.name AS "Name", p.area_id AS "AreaId" FROM pharmacy p
            WHERE p.active AND ({allAreas} OR p.area_id = ANY({list})) AND (NOT {hasSearch} OR p.name ILIKE {like} OR p.system_code ILIKE {like})
            ORDER BY p.name, p.id LIMIT {take}
            """).ToListAsync(ct);
    }

    public async Task<RepRef?> GetRepAsync(Guid repId, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQuery<RepRef>($"""SELECT id AS "Id", full_name AS "FullName", is_active AS "Active" FROM app_user WHERE id = {repId}""").ToListAsync(ct);
        return rows.Count == 0 ? null : rows[0];
    }

    public async Task<IReadOnlyList<Guid>> RepAreasAsync(Guid repId, CancellationToken ct = default) =>
        await db.Database.SqlQuery<Guid>($"""SELECT area_id AS "Value" FROM rep_area WHERE rep_id = {repId} AND ended_at IS NULL ORDER BY area_id""").ToListAsync(ct);

    public async Task<bool> SetRepAreasAsync(Guid repId, IReadOnlyList<Guid> areaIds, Guid? by, AuditRecord audit, CancellationToken ct = default)
    {
        var wanted = areaIds.ToArray();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var found = await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM area WHERE id = ANY({wanted})""").SingleAsync(ct);
        if (found != wanted.Length) return false;
        await db.Database.ExecuteSqlAsync($"UPDATE rep_area SET ended_at = now() WHERE rep_id = {repId} AND ended_at IS NULL AND NOT (area_id = ANY({wanted}))", ct);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO rep_area (rep_id, area_id, assigned_by)
            SELECT {repId}, a, {by} FROM unnest({wanted}) AS a
            WHERE NOT EXISTS (SELECT 1 FROM rep_area r WHERE r.rep_id = {repId} AND r.area_id = a AND r.ended_at IS NULL)
            """, ct);
        db.AuditLog.Add(EfAdminStore.ToRow(audit));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }
}
