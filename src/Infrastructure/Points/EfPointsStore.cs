using AxilRep.Application.Admin;
using AxilRep.Application.Orders;
using AxilRep.Application.Points;
using AxilRep.Infrastructure.Admin;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Infrastructure.Points;

/// <summary>The points ledger and supplier invoices in PostgreSQL. The database keeps the ledger append-only and the balance non-negative; each write is one transaction with its audit row.</summary>
public sealed class EfPointsStore(AxilDbContext db) : IPointsStore
{
    private sealed class Due { public long Id { get; set; } public Guid PharmacyId { get; set; } public int Remaining { get; set; } }
    private sealed class Counts { public int Total { get; set; } }

    public async Task<int> BalanceAsync(Guid pharmacyId, CancellationToken ct = default) =>
        await db.Database.SqlQuery<int>($"""SELECT COALESCE((SELECT points FROM points_balance WHERE pharmacy_id = {pharmacyId}), 0) AS "Value" """).SingleAsync(ct);

    public async Task<DateTimeOffset?> NextExpiryAsync(Guid pharmacyId, DateTimeOffset now, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQuery<DateTimeOffset>($"""
            SELECT e.expires_at AS "Value" FROM points_ledger e
            WHERE e.pharmacy_id = {pharmacyId} AND e.type = 'earn' AND e.expires_at > {now}
              AND NOT EXISTS (SELECT 1 FROM points_ledger x WHERE x.expired_entry_id = e.id)
            ORDER BY e.expires_at LIMIT 1
            """).ToListAsync(ct);
        return rows.Count == 0 ? null : rows[0];
    }

    public async Task<LedgerPage> LedgerAsync(Guid pharmacyId, int skip, int take, CancellationToken ct = default)
    {
        var total = await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM points_ledger WHERE pharmacy_id = {pharmacyId}""").SingleAsync(ct);
        var rows = await db.Database.SqlQuery<LedgerEntry>($"""
            SELECT id AS "Id", type AS "Type", points AS "Points", ref_type AS "RefType", ref_id AS "RefId", expires_at AS "ExpiresAt", note AS "Note", created_at AS "CreatedAt"
            FROM points_ledger WHERE pharmacy_id = {pharmacyId} ORDER BY id DESC OFFSET {skip} LIMIT {take}
            """).ToListAsync(ct);
        return new LedgerPage(rows, total);
    }

    public async Task<bool> EarnForOrderAsync(Guid pharmacyId, Guid orderId, int points, DateTimeOffset expiresAt, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var n = await db.Database.ExecuteSqlAsync($"""
            INSERT INTO points_ledger (pharmacy_id, type, points, ref_type, ref_id, expires_at, note)
            VALUES ({pharmacyId}, 'earn', {points}, 'order', {orderId}, {expiresAt}, 'Earned on delivery')
            ON CONFLICT (ref_type, ref_id) WHERE type = 'earn' DO NOTHING
            """, ct);
        await tx.CommitAsync(ct);
        return n > 0;
    }

    public async Task<int> RefundOrderAsync(Guid pharmacyId, Guid orderId, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var redeemed = await db.Database.SqlQuery<int>($"""SELECT COALESCE(-sum(points), 0)::int AS "Value" FROM points_ledger WHERE type = 'redeem' AND ref_id = {orderId}""").SingleAsync(ct);
        var refunded = await db.Database.SqlQuery<int>($"""SELECT COALESCE(sum(points), 0)::int AS "Value" FROM points_ledger WHERE type = 'adjust' AND ref_type = 'order' AND ref_id = {orderId} AND points > 0""").SingleAsync(ct);
        var back = redeemed - refunded;
        if (back <= 0) return 0;
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO points_ledger (pharmacy_id, type, points, ref_type, ref_id, note) VALUES ({pharmacyId}, 'adjust', {back}, 'order', {orderId}, 'Returned: the order did not go through')
            """, ct);
        await tx.CommitAsync(ct);
        return back;
    }

    public async Task<AdjustOutcome> AdjustAsync(Guid pharmacyId, int points, string note, Guid by, AuditRecord audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            await db.Database.ExecuteSqlAsync($"INSERT INTO points_ledger (pharmacy_id, type, points, user_id, note) VALUES ({pharmacyId}, 'adjust', {points}, {by}, {note})", ct);
        }
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.CheckViolation) { return AdjustOutcome.WouldGoBelowZero; }
        db.AuditLog.Add(EfAdminStore.ToRow(audit));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return AdjustOutcome.Ok;
    }

    public async Task<ExpireResult> ExpireDueAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        // unspent = what an earned entry still holds after the net spending is taken from the oldest entries first (a positive adjustment is credit that never lapses)
        var due = await db.Database.SqlQuery<Due>($"""
            WITH e AS (
                SELECT id, pharmacy_id, points, expires_at, sum(points) OVER (PARTITION BY pharmacy_id ORDER BY expires_at, id) - points AS before
                FROM points_ledger WHERE type = 'earn'),
            sp AS (SELECT pharmacy_id, GREATEST(0, -sum(points)) AS spent FROM points_ledger WHERE type IN ('redeem', 'adjust') GROUP BY pharmacy_id)
            SELECT e.id AS "Id", e.pharmacy_id AS "PharmacyId", (e.points - LEAST(e.points, GREATEST(0, COALESCE(sp.spent, 0) - e.before)))::int AS "Remaining"
            FROM e LEFT JOIN sp ON sp.pharmacy_id = e.pharmacy_id
            WHERE e.expires_at <= {now} AND NOT EXISTS (SELECT 1 FROM points_ledger x WHERE x.expired_entry_id = e.id)
            ORDER BY e.id
            """).ToListAsync(ct);
        int entries = 0, points = 0, skipped = 0;
        foreach (var d in due.Where(x => x.Remaining > 0))
        {
            try
            {
                await db.Database.ExecuteSqlAsync($"INSERT INTO points_ledger (pharmacy_id, type, points, expired_entry_id, note) VALUES ({d.PharmacyId}, 'expire', {-d.Remaining}, {d.Id}, 'Expired')", ct);
                entries++; points += d.Remaining;
            }
            catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.CheckViolation or PostgresErrorCodes.UniqueViolation) { skipped++; }
        }
        return new ExpireResult(entries, points, skipped);
    }

    public async Task<IReadOnlyList<Guid>> DuplicateInvoicesAsync(string supplier, string invoiceNo, Guid? exceptId, CancellationToken ct = default)
    {
        var except = exceptId ?? Guid.Empty;
        return await db.Database.SqlQuery<Guid>($"""
            SELECT id AS "Value" FROM supplier_invoice
            WHERE lower(btrim(invoice_no)) = lower(btrim({invoiceNo})) AND lower(btrim(supplier_name)) = lower(btrim({supplier})) AND id <> {except} ORDER BY created_at
            """).ToListAsync(ct);
    }

    public async Task<bool> InvoiceFileUsableAsync(Guid fileId, CancellationToken ct = default) =>
        await db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM stored_file f WHERE f.id = {fileId} AND f.purged_at IS NULL AND NOT EXISTS (SELECT 1 FROM supplier_invoice i WHERE i.file_id = f.id)
            """).SingleAsync(ct) > 0;

    public async Task<Guid?> CreateInvoiceAsync(NewInvoice i, AuditRecord audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO supplier_invoice (id, pharmacy_id, supplier_name, invoice_no, invoice_date, amount, file_id)
                VALUES ({i.Id}, {i.PharmacyId}, {i.SupplierName}, {i.InvoiceNo}, {i.InvoiceDate}, {i.Amount}, {i.FileId})
                """, ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation) { return null; }
        db.AuditLog.Add(EfAdminStore.ToRow(audit));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return i.Id;
    }

    private const string InvoiceSelect = """
        SELECT i.id AS "Id", i.pharmacy_id AS "PharmacyId", p.name AS "PharmacyName", p.area_id AS "PharmacyAreaId", i.supplier_name AS "SupplierName", i.invoice_no AS "InvoiceNo",
               i.invoice_date AS "InvoiceDate", i.amount AS "Amount", i.file_id AS "FileId", i.status AS "Status", i.decided_by AS "DecidedBy", i.decided_at AS "DecidedAt",
               i.reject_reason AS "RejectReason", i.points_awarded AS "PointsAwarded", i.created_at AS "CreatedAt"
        FROM supplier_invoice i JOIN pharmacy p ON p.id = i.pharmacy_id
        """;

    private sealed class InvoiceRow
    {
        public Guid Id { get; set; } public Guid PharmacyId { get; set; } public string PharmacyName { get; set; } = ""; public Guid? PharmacyAreaId { get; set; }
        public string SupplierName { get; set; } = ""; public string InvoiceNo { get; set; } = ""; public DateOnly InvoiceDate { get; set; } public decimal Amount { get; set; }
        public Guid FileId { get; set; } public string Status { get; set; } = ""; public Guid? DecidedBy { get; set; } public DateTimeOffset? DecidedAt { get; set; }
        public string? RejectReason { get; set; } public int? PointsAwarded { get; set; } public DateTimeOffset CreatedAt { get; set; }
    }

    private async Task<InvoiceView> WithDuplicatesAsync(InvoiceRow r, CancellationToken ct) =>
        new(r.Id, r.PharmacyId, r.PharmacyName, r.PharmacyAreaId, r.SupplierName, r.InvoiceNo, r.InvoiceDate, r.Amount, r.FileId, r.Status, r.DecidedBy, r.DecidedAt, r.RejectReason, r.PointsAwarded, r.CreatedAt,
            await DuplicateInvoicesAsync(r.SupplierName, r.InvoiceNo, r.Id, ct));

    public async Task<InvoiceView?> GetInvoiceAsync(Guid id, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQueryRaw<InvoiceRow>(InvoiceSelect + " WHERE i.id = {0}", id).ToListAsync(ct);
        return rows.Count == 0 ? null : await WithDuplicatesAsync(rows[0], ct);
    }

    public async Task<InvoicePage> ListInvoicesAsync(InvoiceQuery q, InvoiceFilter f, CancellationToken ct = default)
    {
        var hasStatus = q.Status is not null; var status = q.Status ?? "";
        var hasOnly = f.OnlyPharmacy is not null; var only = f.OnlyPharmacy ?? Guid.Empty;
        var allAreas = f.Areas is null; var areas = (f.Areas ?? []).ToArray();
        var total = await db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM supplier_invoice i JOIN pharmacy p ON p.id = i.pharmacy_id
            WHERE (NOT {hasStatus} OR i.status = {status}) AND (CASE WHEN {hasOnly} THEN i.pharmacy_id = {only} ELSE ({allAreas} OR p.area_id = ANY({areas})) END)
            """).SingleAsync(ct);
        var rows = await db.Database.SqlQueryRaw<InvoiceRow>(InvoiceSelect + """
             WHERE ({0} = false OR i.status = {1}) AND (CASE WHEN {2} THEN i.pharmacy_id = {3} ELSE ({4} OR p.area_id = ANY({5})) END)
             ORDER BY (i.status = 'submitted') DESC, i.created_at DESC, i.id OFFSET {6} LIMIT {7}
            """, hasStatus, status, hasOnly, only, allAreas, areas, q.Skip, q.Take).ToListAsync(ct);
        var items = new List<InvoiceView>();
        foreach (var r in rows) items.Add(await WithDuplicatesAsync(r, ct));
        return new InvoicePage(items, total);
    }

    public async Task<InvoiceOutcome> DecideInvoiceAsync(Guid id, bool approve, Guid by, string? reason, int points, DateTimeOffset expiresAt, AuditRecord audit, CancellationToken ct = default)
    {
        var status = approve ? "approved" : "rejected"; int? awarded = approve ? points : null;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var n = await db.Database.ExecuteSqlAsync($"""
            UPDATE supplier_invoice SET status = {status}, decided_by = {by}, decided_at = now(), reject_reason = {reason}, points_awarded = {awarded} WHERE id = {id} AND status = 'submitted'
            """, ct);
        if (n == 0)
            return await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM supplier_invoice WHERE id = {id}""").SingleAsync(ct) > 0 ? InvoiceOutcome.NotSubmitted : InvoiceOutcome.NotFound;
        if (approve && points > 0)
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO points_ledger (pharmacy_id, type, points, ref_type, ref_id, expires_at, user_id, note)
                SELECT pharmacy_id, 'earn', {points}, 'supplier_invoice', id, {expiresAt}, {by}, 'Earned on an approved supplier invoice' FROM supplier_invoice WHERE id = {id}
                """, ct);
        db.AuditLog.Add(EfAdminStore.ToRow(audit));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return InvoiceOutcome.Ok;
    }
}

/// <summary>What the checkout may spend: the stored balance.</summary>
public sealed class EfPointsBalance(AxilDbContext db) : IPointsBalance
{
    public async Task<int> GetAvailableAsync(Guid pharmacyId, CancellationToken ct = default) =>
        await db.Database.SqlQuery<int>($"""SELECT COALESCE((SELECT points FROM points_balance WHERE pharmacy_id = {pharmacyId}), 0) AS "Value" """).SingleAsync(ct);
}
