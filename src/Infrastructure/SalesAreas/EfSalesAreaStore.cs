using AxilRep.Application.Admin;
using AxilRep.Application.SalesAreas;
using AxilRep.Infrastructure.Admin;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Infrastructure.SalesAreas;

/// <summary>Sales areas and pharmacy assignments in PostgreSQL. Each change is one transaction with its audit record; ended assignments stay as history.</summary>
public sealed class EfSalesAreaStore(AxilDbContext db) : ISalesAreaStore
{
    private sealed class PharmacyRow
    {
        public Guid Id { get; set; }
        public string SystemCode { get; set; } = "";
        public string Name { get; set; } = "";
        public Guid? AreaId { get; set; }
        public Guid? SalesAreaId { get; set; }
        public Guid? TeleSalesId { get; set; }
        public string? TeleSalesName { get; set; }
        public Guid? SalesRepId { get; set; }
        public string? SalesRepName { get; set; }
    }

    private static string Like(string? s) => s is null ? "" : "%" + s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";

    public async Task<IReadOnlyList<SalesAreaView>> ListAreasAsync(bool includeInactive, CancellationToken ct = default) =>
        await db.Database.SqlQuery<SalesAreaView>($"""
            SELECT a.id AS "Id", a.code AS "Code", a.name_en AS "NameEn", a.name_ar AS "NameAr", a.active AS "Active",
                   (SELECT count(*)::int FROM pharmacy_sales_area x WHERE x.sales_area_id = a.id) AS "PharmacyCount"
            FROM sales_area a WHERE {includeInactive} OR a.active ORDER BY a.code, a.id
            """).ToListAsync(ct);

    public async Task<SalesAreaView?> GetAreaAsync(Guid id, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQuery<SalesAreaView>($"""
            SELECT a.id AS "Id", a.code AS "Code", a.name_en AS "NameEn", a.name_ar AS "NameAr", a.active AS "Active",
                   (SELECT count(*)::int FROM pharmacy_sales_area x WHERE x.sales_area_id = a.id) AS "PharmacyCount"
            FROM sales_area a WHERE a.id = {id}
            """).ToListAsync(ct);
        return rows.Count == 0 ? null : rows[0];
    }

    public async Task<Guid?> CreateAreaAsync(SalesAreaInput i, AuditRecord audit, CancellationToken ct = default)
    {
        var id = Guid.NewGuid();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            await db.Database.ExecuteSqlAsync($"INSERT INTO sales_area (id, code, name_en, name_ar, active) VALUES ({id}, {i.Code}, {i.NameEn}, {i.NameAr}, {i.Active})", ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation) { return null; }
        db.AuditLog.Add(EfAdminStore.ToRow(audit with { EntityId = id.ToString() }));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return id;
    }

    public async Task<bool?> UpdateAreaAsync(Guid id, SalesAreaInput i, AuditRecord audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        int n;
        try
        {
            n = await db.Database.ExecuteSqlAsync($"UPDATE sales_area SET code = {i.Code}, name_en = {i.NameEn}, name_ar = {i.NameAr}, active = {i.Active} WHERE id = {id}", ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation) { return false; }
        if (n == 0) return null;
        db.AuditLog.Add(EfAdminStore.ToRow(audit));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<PharmacyScopeRef?> GetPharmacyAsync(Guid id, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQuery<PharmacyScopeRef>($"""SELECT id AS "Id", area_id AS "AreaId" FROM pharmacy WHERE id = {id}""").ToListAsync(ct);
        return rows.Count == 0 ? null : rows[0];
    }

    public async Task<AssignmentUser?> GetUserAsync(Guid id, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQuery<AssignmentUser>($"""SELECT id AS "Id", full_name AS "FullName", is_active AS "Active" FROM app_user WHERE id = {id}""").ToListAsync(ct);
        return rows.Count == 0 ? null : rows[0];
    }

    public async Task<SalesPharmacyPage> ListPharmaciesAsync(SalesPharmacyQuery q, SalesPharmacyScope scope, CancellationToken ct = default)
    {
        var hasSearch = q.Search is not null; var like = Like(q.Search);
        var allAreas = scope.Areas is null; var areas = (scope.Areas ?? []).ToArray();
        var hasOnly = scope.OnlyUser is not null; var only = scope.OnlyUser ?? Guid.Empty;
        var hasSa = q.SalesAreaId is not null; var sa = q.SalesAreaId ?? Guid.Empty;
        var hasUser = q.UserId is not null; var user = q.UserId ?? Guid.Empty;
        var unassigned = q.Unassigned;
        // a manager sees the pharmacies of their areas; anyone else only the pharmacies where they hold an open assignment
        var total = await db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM pharmacy p
            LEFT JOIN pharmacy_sales_area psa ON psa.pharmacy_id = p.id
            LEFT JOIN pharmacy_assignment t ON t.pharmacy_id = p.id AND t.role = 'tele_sales' AND t.ended_at IS NULL
            LEFT JOIN pharmacy_assignment r ON r.pharmacy_id = p.id AND r.role = 'sales_rep' AND r.ended_at IS NULL
            WHERE p.active
              AND (CASE WHEN {hasOnly} THEN (t.user_id = {only} OR r.user_id = {only}) ELSE ({allAreas} OR p.area_id = ANY({areas})) END)
              AND (NOT {hasSearch} OR p.name ILIKE {like} OR p.system_code ILIKE {like})
              AND (NOT {hasSa} OR psa.sales_area_id = {sa})
              AND (NOT {hasUser} OR t.user_id = {user} OR r.user_id = {user})
              AND (NOT {unassigned} OR t.id IS NULL OR r.id IS NULL)
            """).SingleAsync(ct);
        var rows = await db.Database.SqlQuery<PharmacyRow>($"""
            SELECT p.id AS "Id", p.system_code AS "SystemCode", p.name AS "Name", p.area_id AS "AreaId", psa.sales_area_id AS "SalesAreaId",
                   t.user_id AS "TeleSalesId", tu.full_name AS "TeleSalesName", r.user_id AS "SalesRepId", ru.full_name AS "SalesRepName"
            FROM pharmacy p
            LEFT JOIN pharmacy_sales_area psa ON psa.pharmacy_id = p.id
            LEFT JOIN pharmacy_assignment t ON t.pharmacy_id = p.id AND t.role = 'tele_sales' AND t.ended_at IS NULL
            LEFT JOIN app_user tu ON tu.id = t.user_id
            LEFT JOIN pharmacy_assignment r ON r.pharmacy_id = p.id AND r.role = 'sales_rep' AND r.ended_at IS NULL
            LEFT JOIN app_user ru ON ru.id = r.user_id
            WHERE p.active
              AND (CASE WHEN {hasOnly} THEN (t.user_id = {only} OR r.user_id = {only}) ELSE ({allAreas} OR p.area_id = ANY({areas})) END)
              AND (NOT {hasSearch} OR p.name ILIKE {like} OR p.system_code ILIKE {like})
              AND (NOT {hasSa} OR psa.sales_area_id = {sa})
              AND (NOT {hasUser} OR t.user_id = {user} OR r.user_id = {user})
              AND (NOT {unassigned} OR t.id IS NULL OR r.id IS NULL)
            ORDER BY p.name, p.id OFFSET {q.Skip} LIMIT {q.Take}
            """).ToListAsync(ct);
        return new SalesPharmacyPage(rows.Select(x => new SalesPharmacyView(x.Id, x.SystemCode, x.Name, x.AreaId, x.SalesAreaId, x.TeleSalesId, x.TeleSalesName, x.SalesRepId, x.SalesRepName)).ToList(), total);
    }

    public async Task<Guid?> GetPharmacySalesAreaAsync(Guid pharmacyId, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQuery<Guid>($"""SELECT sales_area_id AS "Value" FROM pharmacy_sales_area WHERE pharmacy_id = {pharmacyId}""").ToListAsync(ct);
        return rows.Count == 0 ? null : rows[0];
    }

    public async Task SetPharmacySalesAreaAsync(Guid pharmacyId, Guid? salesAreaId, AuditRecord audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (salesAreaId is null) await db.Database.ExecuteSqlAsync($"DELETE FROM pharmacy_sales_area WHERE pharmacy_id = {pharmacyId}", ct);
        else await db.Database.ExecuteSqlAsync($"""
            INSERT INTO pharmacy_sales_area (pharmacy_id, sales_area_id) VALUES ({pharmacyId}, {salesAreaId})
            ON CONFLICT (pharmacy_id) DO UPDATE SET sales_area_id = EXCLUDED.sales_area_id
            """, ct);
        db.AuditLog.Add(EfAdminStore.ToRow(audit));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<PharmacyAssignmentView>> HistoryAsync(Guid pharmacyId, CancellationToken ct = default) =>
        await db.Database.SqlQuery<PharmacyAssignmentView>($"""
            SELECT a.id AS "Id", a.pharmacy_id AS "PharmacyId", a.role AS "Role", a.user_id AS "UserId", u.full_name AS "UserName",
                   a.assigned_at AS "AssignedAt", a.assigned_by AS "AssignedBy", a.ended_at AS "EndedAt", a.reason AS "Reason"
            FROM pharmacy_assignment a JOIN app_user u ON u.id = a.user_id
            WHERE a.pharmacy_id = {pharmacyId} ORDER BY a.assigned_at DESC, a.id
            """).ToListAsync(ct);

    public async Task<Guid?> OpenAssigneeAsync(Guid pharmacyId, string role, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQuery<Guid>($"""SELECT user_id AS "Value" FROM pharmacy_assignment WHERE pharmacy_id = {pharmacyId} AND role = {role} AND ended_at IS NULL""").ToListAsync(ct);
        return rows.Count == 0 ? null : rows[0];
    }

    public async Task<Guid?> ReassignAsync(Guid pharmacyId, string role, Guid? userId, Guid by, string? reason, AuditRecord audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var before = await db.Database.SqlQuery<Guid>($"""
            SELECT user_id AS "Value" FROM pharmacy_assignment WHERE pharmacy_id = {pharmacyId} AND role = {role} AND ended_at IS NULL FOR UPDATE
            """).ToListAsync(ct);
        await db.Database.ExecuteSqlAsync($"""
            UPDATE pharmacy_assignment SET ended_at = now(), ended_by = {by}, reason = {reason} WHERE pharmacy_id = {pharmacyId} AND role = {role} AND ended_at IS NULL
            """, ct);
        if (userId is { } u)
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO pharmacy_assignment (pharmacy_id, role, user_id, assigned_by, reason) VALUES ({pharmacyId}, {role}, {u}, {by}, {reason})
                """, ct);
        db.AuditLog.Add(EfAdminStore.ToRow(audit));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return before.Count == 0 ? null : before[0];
    }
}
