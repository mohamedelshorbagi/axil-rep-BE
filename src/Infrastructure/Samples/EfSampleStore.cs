using AxilRep.Application.Admin;
using AxilRep.Application.Samples;
using AxilRep.Application.Targets;
using AxilRep.Infrastructure.Admin;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Infrastructure.Samples;

public sealed class EfSampleStore(AxilDbContext db) : ISampleStore
{
    private sealed class RepRow { public Guid Id { get; set; } public string Name { get; set; } = ""; public bool Active { get; set; } }

    public async Task<TargetRep?> RepAsync(Guid id, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQuery<RepRow>($"""SELECT id AS "Id", full_name AS "Name", is_active AS "Active" FROM app_user WHERE id = {id}""").ToListAsync(ct);
        if (rows.Count == 0) return null;
        var areas = await db.Database.SqlQuery<Guid>($"""SELECT area_id AS "Value" FROM rep_area WHERE rep_id = {id} AND ended_at IS NULL""").ToListAsync(ct);
        return new TargetRep(rows[0].Id, rows[0].Name, rows[0].Active, areas);
    }

    public async Task<IReadOnlyList<SampleBalanceRow>> BalancesAsync(Guid repId, CancellationToken ct = default) =>
        await db.Database.SqlQuery<SampleBalanceRow>($"""
            SELECT b.product_id AS "ProductId", p.code AS "Code", p.name_en AS "NameEn", p.name_ar AS "NameAr", b.units AS "Units"
            FROM sample_balance b JOIN product p ON p.id = b.product_id WHERE b.rep_id = {repId} ORDER BY p.name_en, p.id
            """).ToListAsync(ct);

    public async Task<SampleMovementPage> MovementsAsync(Guid repId, Guid? productId, int skip, int take, CancellationToken ct = default)
    {
        var has = productId is not null; var pid = productId ?? Guid.Empty;
        var total = await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM sample_movement WHERE rep_id = {repId} AND (NOT {has} OR product_id = {pid})""").SingleAsync(ct);
        var rows = await db.Database.SqlQuery<SampleMovementRow>($"""
            SELECT m.id AS "Id", m.product_id AS "ProductId", p.code AS "ProductCode", m.type AS "Type", m.units AS "Units", m.visit_sample_id AS "VisitSampleId", m.note AS "Note", m.created_at AS "CreatedAt"
            FROM sample_movement m JOIN product p ON p.id = m.product_id WHERE m.rep_id = {repId} AND (NOT {has} OR m.product_id = {pid}) ORDER BY m.id DESC OFFSET {skip} LIMIT {take}
            """).ToListAsync(ct);
        return new SampleMovementPage(rows, total);
    }

    public async Task<SampleOutcome> MoveAsync(Guid repId, Guid productId, string type, int units, string? note, Guid by, AuditRecord audit, CancellationToken ct = default)
    {
        if (await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM product WHERE id = {productId}""").SingleAsync(ct) == 0) return SampleOutcome.UnknownProduct;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            await db.Database.ExecuteSqlAsync($"INSERT INTO sample_movement (rep_id, product_id, type, units, user_id, note) VALUES ({repId}, {productId}, {type}, {units}, {by}, {note})", ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation) { return SampleOutcome.WouldGoBelowZero; }
        db.AuditLog.Add(EfAdminStore.ToRow(audit));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return SampleOutcome.Ok;
    }
}
