using AxilRep.Application.Admin;
using AxilRep.Application.Forecast;
using AxilRep.Infrastructure.Admin;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AxilRep.Infrastructure.Forecast;

public sealed class EfForecastStore(AxilDbContext db) : IForecastStore
{
    public async Task<IReadOnlyList<ProductRef>> ProductsAsync(IReadOnlyCollection<Guid> ids, IReadOnlyCollection<string> codes, CancellationToken ct = default)
    {
        var idArr = ids.ToArray(); var lower = codes.Select(c => c.ToLowerInvariant()).ToArray();
        return await db.Database.SqlQuery<ProductRef>($"""
            SELECT id AS "Id", code AS "Code", active AS "Active" FROM product WHERE id = ANY({idArr}) OR lower(code) = ANY({lower})
            """).ToListAsync(ct);
    }

    public async Task<(int Created, int Updated)> UpsertForecastAsync(DateOnly period, IReadOnlyList<(Guid ProductId, int Quantity)> items, Guid by, AuditRecord audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        int created = 0, updated = 0;
        foreach (var (pid, qty) in items)
        {
            var wasNew = await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM forecast WHERE period = {period} AND product_id = {pid}""").SingleAsync(ct) == 0;
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO forecast (period, product_id, quantity, set_by) VALUES ({period}, {pid}, {qty}, {by})
                ON CONFLICT (period, product_id) DO UPDATE SET quantity = EXCLUDED.quantity, set_by = EXCLUDED.set_by
                """, ct);
            if (wasNew) created++; else updated++;
        }
        db.AuditLog.Add(EfAdminStore.ToRow(audit)); await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return (created, updated);
    }

    public async Task<IReadOnlyList<ForecastRow>> ListForecastAsync(DateOnly from, DateOnly to, Guid? productId, CancellationToken ct = default) =>
        await db.Database.SqlQuery<ForecastRow>($"""
            SELECT f.period AS "Period", f.product_id AS "ProductId", p.code AS "ProductCode", p.name_en AS "NameEn", p.name_ar AS "NameAr", f.quantity AS "Quantity"
            FROM forecast f JOIN product p ON p.id = f.product_id
            WHERE f.period >= {from} AND f.period <= {to} AND ({productId}::uuid IS NULL OR f.product_id = {productId}) ORDER BY f.period, p.code LIMIT 5000
            """).ToListAsync(ct);

    public async Task<IReadOnlyDictionary<string, SalesEmployee>> FindEmployeesAsync(IReadOnlyList<string> emails, CancellationToken ct = default)
    {
        var lower = emails.Select(e => e.ToLowerInvariant()).ToArray();
        var rows = await db.Database.SqlQuery<EmpRow>($"""
            SELECT u.id AS "Id", u.email AS "Email", u.full_name AS "Name", u.is_active AS "Active",
                   coalesce((SELECT array_agg(ra.area_id) FROM rep_area ra WHERE ra.rep_id = u.id AND ra.ended_at IS NULL), ARRAY[]::uuid[]) AS "Areas"
            FROM app_user u WHERE lower(u.email) = ANY({lower})
            """).ToListAsync(ct);
        return rows.ToDictionary(r => r.Email, r => new SalesEmployee(r.Id, r.Name, r.Active, r.Areas), StringComparer.OrdinalIgnoreCase);
    }
    private sealed record EmpRow(Guid Id, string Email, string Name, bool Active, Guid[] Areas);

    public async Task<ISet<(Guid Employee, DateOnly Month, Guid? Product)>> ExistingSalesAsync(IReadOnlyList<Guid> employees, IReadOnlyList<DateOnly> months, CancellationToken ct = default)
    {
        var emp = employees.ToArray(); var mo = months.ToArray();
        var rows = await db.Database.SqlQuery<KeyRow>($"""SELECT employee_id AS "Employee", month AS "Month", product_id AS "Product" FROM employee_sales WHERE employee_id = ANY({emp}) AND month = ANY({mo})""").ToListAsync(ct);
        return rows.Select(r => (r.Employee, r.Month, r.Product)).ToHashSet();
    }
    private sealed record KeyRow(Guid Employee, DateOnly Month, Guid? Product);

    public async Task<Guid> SaveSalesAsync(string? fileName, IReadOnlyList<NewSalesRow> rows, Guid by, AuditRecord audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var id = Guid.NewGuid(); var n = rows.Count;
        await db.Database.ExecuteSqlAsync($"INSERT INTO employee_sales_import (id, uploaded_by, original_name, row_count) VALUES ({id}, {by}, {fileName}, {n})", ct);
        foreach (var r in rows)
        {
            if (r.ProductId is { } pid)
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO employee_sales (import_id, employee_id, month, product_id, quantity, amount) VALUES ({id}, {r.EmployeeId}, {r.Month}, {pid}, {r.Quantity}, {r.Amount})
                    ON CONFLICT (employee_id, month, product_id) WHERE product_id IS NOT NULL DO UPDATE SET import_id = EXCLUDED.import_id, quantity = EXCLUDED.quantity, amount = EXCLUDED.amount
                    """, ct);
            else
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO employee_sales (import_id, employee_id, month, product_id, quantity, amount) VALUES ({id}, {r.EmployeeId}, {r.Month}, NULL, {r.Quantity}, {r.Amount})
                    ON CONFLICT (employee_id, month) WHERE product_id IS NULL DO UPDATE SET import_id = EXCLUDED.import_id, quantity = EXCLUDED.quantity, amount = EXCLUDED.amount
                    """, ct);
        }
        db.AuditLog.Add(EfAdminStore.ToRow(audit with { EntityId = id.ToString() })); await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return id;
    }

    public async Task<IReadOnlyList<SalesLine>> ListSalesAsync(DateOnly? from, DateOnly? to, Guid? employeeId, SalesFilter f, CancellationToken ct = default)
    {
        var allAreas = f.Areas is null; var areas = f.Areas?.ToArray() ?? [];
        return await db.Database.SqlQuery<SalesLine>($"""
            SELECT s.employee_id AS "EmployeeId", u.full_name AS "EmployeeName", u.email AS "Email", s.month AS "Month", p.code AS "ProductCode", s.quantity AS "Quantity", s.amount AS "Amount"
            FROM employee_sales s JOIN app_user u ON u.id = s.employee_id LEFT JOIN product p ON p.id = s.product_id
            WHERE ({from}::date IS NULL OR s.month >= {from}) AND ({to}::date IS NULL OR s.month <= {to}) AND ({employeeId}::uuid IS NULL OR s.employee_id = {employeeId})
              AND ({allAreas} OR EXISTS (SELECT 1 FROM rep_area ra WHERE ra.rep_id = s.employee_id AND ra.ended_at IS NULL AND ra.area_id = ANY({areas})))
            ORDER BY s.month DESC, u.full_name, p.code LIMIT 2000
            """).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<SalesImportView>> ImportsAsync(int take, CancellationToken ct = default) =>
        await db.Database.SqlQuery<SalesImportView>($"""
            SELECT i.id AS "Id", i.original_name AS "FileName", i.row_count AS "RowCount", u.full_name AS "UploadedByName", i.created_at AS "CreatedAt"
            FROM employee_sales_import i LEFT JOIN app_user u ON u.id = i.uploaded_by ORDER BY i.created_at DESC LIMIT {take}
            """).ToListAsync(ct);
}
