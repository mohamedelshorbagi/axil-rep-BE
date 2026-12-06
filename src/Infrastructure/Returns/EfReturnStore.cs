using AxilRep.Application.Admin;
using AxilRep.Application.Returns;
using AxilRep.Infrastructure.Admin;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Infrastructure.Returns;

/// <summary>Returns and their lines in PostgreSQL. The database keeps the status moves (submitted → approved/rejected → received); each write is one transaction with its audit row.</summary>
public sealed class EfReturnStore(AxilDbContext db) : IReturnStore
{
    private sealed class Head
    {
        public Guid Id { get; set; }
        public long ReturnNo { get; set; }
        public Guid PharmacyId { get; set; }
        public string PharmacyName { get; set; } = "";
        public Guid? PharmacyAreaId { get; set; }
        public Guid? OrderId { get; set; }
        public string Status { get; set; } = "";
        public string? Note { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public Guid? DecidedBy { get; set; }
        public DateTimeOffset? DecidedAt { get; set; }
        public string? RejectReason { get; set; }
        public Guid? ReplacementOrderId { get; set; }
        public DateTimeOffset? ReceivedAt { get; set; }
    }

    public async Task<Guid> CreateAsync(NewReturn r, AuditRecord audit, CancellationToken ct = default)
    {
        var id = Guid.NewGuid();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlAsync($"INSERT INTO return_request (id, pharmacy_id, order_id, submitted_by, note) VALUES ({id}, {r.PharmacyId}, {r.OrderId}, {r.SubmittedBy}, {r.Note})", ct);
        foreach (var l in r.Lines)
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO return_line (request_id, product_id, quantity, expiry_date, batch_no) VALUES ({id}, {l.ProductId}, {l.Quantity}, {l.ExpiryDate}, {l.BatchNo})
                """, ct);
        db.AuditLog.Add(EfAdminStore.ToRow(audit with { EntityId = id.ToString() }));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return id;
    }

    public async Task<ReturnView?> GetAsync(Guid id, CancellationToken ct = default)
    {
        var heads = await db.Database.SqlQuery<Head>($"""
            SELECT r.id AS "Id", r.return_no AS "ReturnNo", r.pharmacy_id AS "PharmacyId", p.name AS "PharmacyName", p.area_id AS "PharmacyAreaId", r.order_id AS "OrderId",
                   r.status AS "Status", r.note AS "Note", r.created_at AS "CreatedAt", r.decided_by AS "DecidedBy", r.decided_at AS "DecidedAt",
                   r.reject_reason AS "RejectReason", r.replacement_order_id AS "ReplacementOrderId", r.received_at AS "ReceivedAt"
            FROM return_request r JOIN pharmacy p ON p.id = r.pharmacy_id WHERE r.id = {id}
            """).ToListAsync(ct);
        if (heads.Count == 0) return null;
        var h = heads[0];
        var lines = await db.Database.SqlQuery<ReturnLineView>($"""
            SELECT l.id AS "Id", l.product_id AS "ProductId", pr.code AS "ProductCode", pr.name_en AS "ProductNameEn", pr.name_ar AS "ProductNameAr", l.quantity AS "Quantity",
                   l.expiry_date AS "ExpiryDate", l.batch_no AS "BatchNo", l.replacement_product_id AS "ReplacementProductId", l.replacement_quantity AS "ReplacementQuantity",
                   l.received_condition AS "ReceivedCondition", l.received_quantity AS "ReceivedQuantity"
            FROM return_line l JOIN product pr ON pr.id = l.product_id WHERE l.request_id = {id} ORDER BY pr.code, l.batch_no, l.id
            """).ToListAsync(ct);
        return new ReturnView(h.Id, h.ReturnNo, h.PharmacyId, h.PharmacyName, h.PharmacyAreaId, h.OrderId, h.Status, h.Note, h.CreatedAt, h.DecidedBy, h.DecidedAt, h.RejectReason,
            h.ReplacementOrderId, h.ReceivedAt, lines);
    }

    public async Task<ReturnPage> ListAsync(ReturnQuery q, ReturnFilter f, CancellationToken ct = default)
    {
        var hasStatus = q.Status is not null; var status = q.Status ?? "";
        var hasPh = q.PharmacyId is not null; var ph = q.PharmacyId ?? Guid.Empty;
        var hasOnly = f.OnlyPharmacy is not null; var only = f.OnlyPharmacy ?? Guid.Empty;
        var allAreas = f.Areas is null; var areas = (f.Areas ?? []).ToArray();
        var total = await db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM return_request r JOIN pharmacy p ON p.id = r.pharmacy_id
            WHERE (NOT {hasStatus} OR r.status = {status}) AND (NOT {hasPh} OR r.pharmacy_id = {ph})
              AND (CASE WHEN {hasOnly} THEN r.pharmacy_id = {only} ELSE ({allAreas} OR p.area_id = ANY({areas})) END)
            """).SingleAsync(ct);
        var rows = await db.Database.SqlQuery<ReturnSummary>($"""
            SELECT r.id AS "Id", r.return_no AS "ReturnNo", r.pharmacy_id AS "PharmacyId", p.name AS "PharmacyName", r.status AS "Status", r.created_at AS "CreatedAt",
                   (SELECT count(*)::int FROM return_line l WHERE l.request_id = r.id) AS "LineCount"
            FROM return_request r JOIN pharmacy p ON p.id = r.pharmacy_id
            WHERE (NOT {hasStatus} OR r.status = {status}) AND (NOT {hasPh} OR r.pharmacy_id = {ph})
              AND (CASE WHEN {hasOnly} THEN r.pharmacy_id = {only} ELSE ({allAreas} OR p.area_id = ANY({areas})) END)
            ORDER BY (r.status = 'submitted') DESC, r.created_at DESC, r.id OFFSET {q.Skip} LIMIT {q.Take}
            """).ToListAsync(ct);
        return new ReturnPage(rows, total);
    }

    private async Task<ReturnOutcome> MissAsync(Guid id, CancellationToken ct) =>
        await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM return_request WHERE id = {id}""").SingleAsync(ct) > 0 ? ReturnOutcome.WrongStatus : ReturnOutcome.NotFound;

    public async Task<ReturnOutcome> DecideAsync(Guid id, bool approve, Guid by, string? reason, IReadOnlyList<LineReplacement> replacements, Guid? replacementOrderId, AuditRecord audit, CancellationToken ct = default)
    {
        var status = approve ? "approved" : "rejected";
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // the lines are set first (still allowed while submitted), then the request moves; the status check is part of the update
        var locked = await db.Database.SqlQuery<string>($"""SELECT status AS "Value" FROM return_request WHERE id = {id} FOR UPDATE""").ToListAsync(ct);
        if (locked.Count == 0) return ReturnOutcome.NotFound;
        if (locked[0] != "submitted") return ReturnOutcome.WrongStatus;
        foreach (var r in replacements)
            await db.Database.ExecuteSqlAsync($"UPDATE return_line SET replacement_product_id = {r.ProductId}, replacement_quantity = {r.Quantity} WHERE id = {r.LineId} AND request_id = {id}", ct);
        var n = await db.Database.ExecuteSqlAsync($"""
            UPDATE return_request SET status = {status}, decided_by = {by}, decided_at = now(), reject_reason = {reason}, replacement_order_id = {replacementOrderId}
            WHERE id = {id} AND status = 'submitted'
            """, ct);
        if (n == 0) return await MissAsync(id, ct);
        db.AuditLog.Add(EfAdminStore.ToRow(audit));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return ReturnOutcome.Ok;
    }

    public async Task<ReturnOutcome> ReceiveAsync(Guid id, Guid by, IReadOnlyList<LineReceipt> lines, AuditRecord audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var locked = await db.Database.SqlQuery<string>($"""SELECT status AS "Value" FROM return_request WHERE id = {id} FOR UPDATE""").ToListAsync(ct);
        if (locked.Count == 0) return ReturnOutcome.NotFound;
        if (locked[0] != "approved") return ReturnOutcome.WrongStatus;
        foreach (var l in lines)
            await db.Database.ExecuteSqlAsync($"UPDATE return_line SET received_condition = {l.Condition}, received_quantity = {l.Quantity} WHERE id = {l.LineId} AND request_id = {id}", ct);
        await db.Database.ExecuteSqlAsync($"UPDATE return_request SET status = 'received', received_by = {by}, received_at = now() WHERE id = {id} AND status = 'approved'", ct);
        db.AuditLog.Add(EfAdminStore.ToRow(audit));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return ReturnOutcome.Ok;
    }
}
