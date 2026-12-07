using AxilRep.Application.Admin;
using AxilRep.Application.PharmacyStock;
using AxilRep.Infrastructure.Admin;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Infrastructure.PharmacyStock;

public sealed class EfPharmacyStockStore(AxilDbContext db) : IPharmacyStockStore
{
    public async Task<PharmacyPlace?> PharmacyAsync(Guid id, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQuery<PharmacyPlace>($"""SELECT id AS "Id", area_id AS "AreaId", active AS "Active" FROM pharmacy WHERE id = {id}""").ToListAsync(ct);
        return rows.Count == 0 ? null : rows[0];
    }

    public async Task<bool> RepMayWorkWithAsync(Guid repId, Guid pharmacyId, CancellationToken ct = default) =>
        await db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM pharmacy p WHERE p.id = {pharmacyId} AND (
                EXISTS (SELECT 1 FROM rep_area ra WHERE ra.rep_id = {repId} AND ra.ended_at IS NULL AND ra.area_id = p.area_id)
                OR EXISTS (SELECT 1 FROM doctor_pharmacy dp JOIN doctor_assignment a ON a.doctor_id = dp.doctor_id AND a.ended_at IS NULL WHERE dp.pharmacy_id = p.id AND a.rep_id = {repId}))
            """).SingleAsync(ct) > 0;

    public async Task<int> CountProductsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default)
    {
        var arr = ids.ToArray();
        return await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM product WHERE id = ANY({arr})""").SingleAsync(ct);
    }

    public async Task<VisitRef?> VisitAsync(Guid id, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQuery<VisitRef>($"""SELECT id AS "Id", rep_id AS "RepId", pharmacy_id AS "PharmacyId", status AS "Status" FROM visit WHERE id = {id}""").ToListAsync(ct);
        return rows.Count == 0 ? null : rows[0];
    }

    public async Task<RecordStockResult> RecordAsync(Guid pharmacyId, Guid? visitId, IReadOnlyList<StockItemInput> items, Guid by, AuditRecord audit, CancellationToken ct = default)
    {
        int saved = 0, dup = 0;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        foreach (var i in items)
        {
            var n = await db.Database.ExecuteSqlAsync($"""
                INSERT INTO pharmacy_stock_record (pharmacy_id, product_id, quantity, visit_id, recorded_by, client_record_id)
                VALUES ({pharmacyId}, {i.ProductId}, {i.Quantity}, {visitId}, {by}, {i.ClientRecordId}) ON CONFLICT (client_record_id) DO NOTHING
                """, ct);
            if (n > 0) saved++; else dup++;
        }
        if (saved > 0) { db.AuditLog.Add(EfAdminStore.ToRow(audit)); await db.SaveChangesAsync(ct); }
        await tx.CommitAsync(ct);
        return new RecordStockResult(saved, dup);
    }

    public async Task<IReadOnlyList<StockLine>> LatestAsync(Guid pharmacyId, CancellationToken ct = default) =>
        await db.Database.SqlQuery<StockLine>($"""
            SELECT p.id AS "ProductId", p.code AS "Code", p.name_en AS "NameEn", p.name_ar AS "NameAr", r.quantity AS "Quantity", r.recorded_at AS "RecordedAt", r.visit_id AS "VisitId"
            FROM (SELECT DISTINCT ON (product_id) product_id, quantity, recorded_at, visit_id FROM pharmacy_stock_record WHERE pharmacy_id = {pharmacyId} ORDER BY product_id, recorded_at DESC, id DESC) r
            JOIN product p ON p.id = r.product_id ORDER BY p.name_en, p.id
            """).ToListAsync(ct);

    public async Task<IReadOnlyList<StockHistoryRow>> HistoryAsync(Guid pharmacyId, Guid productId, int take, CancellationToken ct = default) =>
        await db.Database.SqlQuery<StockHistoryRow>($"""
            SELECT id AS "Id", quantity AS "Quantity", visit_id AS "VisitId", recorded_by AS "RecordedBy", recorded_at AS "RecordedAt"
            FROM pharmacy_stock_record WHERE pharmacy_id = {pharmacyId} AND product_id = {productId} ORDER BY recorded_at DESC, id DESC LIMIT {take}
            """).ToListAsync(ct);

    public async Task<bool> SetAvailabilityAsync(Guid visitId, IReadOnlyList<AvailabilityInput> items, AuditRecord audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            foreach (var i in items)
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO visit_availability (visit_id, product_id, available, quantity) VALUES ({visitId}, {i.ProductId}, {i.Available}, {i.Quantity})
                    ON CONFLICT (visit_id, product_id) DO UPDATE SET available = EXCLUDED.available, quantity = EXCLUDED.quantity
                    """, ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation) { return false; }   // the visit was completed in the meantime
        db.AuditLog.Add(EfAdminStore.ToRow(audit)); await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return true;
    }

    public async Task<IReadOnlyList<AvailabilityRow>> AvailabilityAsync(Guid visitId, CancellationToken ct = default) =>
        await db.Database.SqlQuery<AvailabilityRow>($"""
            SELECT p.id AS "ProductId", p.code AS "Code", p.name_en AS "NameEn", p.name_ar AS "NameAr", a.available AS "Available", a.quantity AS "Quantity"
            FROM visit_availability a JOIN product p ON p.id = a.product_id WHERE a.visit_id = {visitId} ORDER BY p.name_en, p.id
            """).ToListAsync(ct);

    public async Task<bool> PhotoFileUsableAsync(Guid fileId, CancellationToken ct = default) =>
        await db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM stored_file f WHERE f.id = {fileId} AND f.purged_at IS NULL AND NOT EXISTS (SELECT 1 FROM visit_photo x WHERE x.file_id = f.id)
            """).SingleAsync(ct) > 0;

    public async Task<VisitPhotoView?> AddPhotoAsync(Guid visitId, VisitPhotoRequest r, AuditRecord audit, CancellationToken ct = default)
    {
        const string Select = """SELECT id AS "Id", visit_id AS "VisitId", file_id AS "FileId", caption AS "Caption", taken_at AS "TakenAt", created_at AS "CreatedAt" FROM visit_photo""";
        var id = Guid.NewGuid();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        int n;
        try
        {
            n = await db.Database.ExecuteSqlAsync($"""
                INSERT INTO visit_photo (id, visit_id, file_id, caption, taken_at, client_photo_id) VALUES ({id}, {visitId}, {r.FileId}, {r.Caption}, {r.TakenAt}, {r.ClientPhotoId})
                ON CONFLICT (client_photo_id) DO NOTHING
                """, ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation) { return null; }
        if (n == 0)
        {
            var again = await db.Database.SqlQueryRaw<VisitPhotoView>(Select + " WHERE client_photo_id = {0}", r.ClientPhotoId!).ToListAsync(ct);
            return again.Count == 0 ? null : again[0];
        }
        db.AuditLog.Add(EfAdminStore.ToRow(audit with { EntityId = visitId.ToString() })); await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return (await db.Database.SqlQueryRaw<VisitPhotoView>(Select + " WHERE id = {0}", id).ToListAsync(ct))[0];
    }

    public async Task<IReadOnlyList<VisitPhotoView>> PhotosAsync(Guid visitId, CancellationToken ct = default) =>
        await db.Database.SqlQuery<VisitPhotoView>($"""
            SELECT id AS "Id", visit_id AS "VisitId", file_id AS "FileId", caption AS "Caption", taken_at AS "TakenAt", created_at AS "CreatedAt" FROM visit_photo WHERE visit_id = {visitId} ORDER BY created_at, id
            """).ToListAsync(ct);
}
