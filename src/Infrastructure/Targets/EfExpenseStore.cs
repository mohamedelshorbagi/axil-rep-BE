using AxilRep.Application.Admin;
using AxilRep.Application.Targets;
using AxilRep.Infrastructure.Admin;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Infrastructure.Targets;

/// <summary>Expense claims in PostgreSQL. The database keeps a decided claim final; each write is one transaction with its audit row.</summary>
public sealed class EfExpenseStore(AxilDbContext db) : IExpenseStore
{
    private const string Select = """
        SELECT c.id AS "Id", c.rep_id AS "RepId", u.full_name AS "RepName", c.expense_type_id AS "ExpenseTypeId", t.name_en AS "TypeNameEn", t.name_ar AS "TypeNameAr",
               c.amount AS "Amount", c.expense_date AS "ExpenseDate", c.description AS "Description", c.receipt_file_id AS "ReceiptFileId", c.status AS "Status",
               c.decided_by AS "DecidedBy", c.decided_at AS "DecidedAt", c.reject_reason AS "RejectReason", c.created_at AS "CreatedAt"
        FROM expense_claim c JOIN app_user u ON u.id = c.rep_id JOIN expense_type t ON t.id = c.expense_type_id
        """;

    public async Task<bool> ExpenseTypeActiveAsync(Guid id, CancellationToken ct = default) =>
        await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM expense_type WHERE id = {id} AND active""").SingleAsync(ct) > 0;

    public async Task<bool> ReceiptUsableAsync(Guid fileId, CancellationToken ct = default) =>
        await db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM stored_file f WHERE f.id = {fileId} AND f.purged_at IS NULL AND NOT EXISTS (SELECT 1 FROM expense_claim c WHERE c.receipt_file_id = f.id)
            """).SingleAsync(ct) > 0;

    public async Task<Guid?> CreateAsync(Guid repId, ExpenseInput i, AuditRecord audit, CancellationToken ct = default)
    {
        var id = Guid.NewGuid();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        int n;
        try
        {
            n = await db.Database.ExecuteSqlAsync($"""
                INSERT INTO expense_claim (id, rep_id, expense_type_id, amount, expense_date, description, receipt_file_id, client_claim_id)
                VALUES ({id}, {repId}, {i.ExpenseTypeId}, {i.Amount}, {i.ExpenseDate}, {i.Description}, {i.ReceiptFileId}, {i.ClientClaimId})
                ON CONFLICT (client_claim_id) DO NOTHING
                """, ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation) { return null; }
        if (n == 0)
            return await db.Database.SqlQuery<Guid>($"""SELECT id AS "Value" FROM expense_claim WHERE client_claim_id = {i.ClientClaimId}""").SingleAsync(ct);
        db.AuditLog.Add(EfAdminStore.ToRow(audit with { EntityId = id.ToString() }));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return id;
    }

    public async Task<ExpenseView?> GetAsync(Guid id, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQueryRaw<ExpenseView>(Select + " WHERE c.id = {0}", id).ToListAsync(ct);
        return rows.Count == 0 ? null : rows[0];
    }

    public async Task<ExpensePage> ListAsync(ExpenseQuery q, TargetFilter f, CancellationToken ct = default)
    {
        var hasStatus = q.Status is not null; var status = q.Status ?? "";
        var hasRep = q.RepId is not null; var rep = q.RepId ?? Guid.Empty;
        var hasFrom = q.From is not null; var from = q.From ?? DateOnly.MinValue;
        var hasTo = q.To is not null; var to = q.To ?? DateOnly.MaxValue;
        var hasOnly = f.OnlyRep is not null; var only = f.OnlyRep ?? Guid.Empty;
        var allAreas = f.Areas is null; var areas = (f.Areas ?? []).ToArray();
        var totals = await db.Database.SqlQuery<TotalRow>($"""
            SELECT count(*)::int AS "Total", COALESCE(sum(c.amount), 0) AS "Amount" FROM expense_claim c
            WHERE (NOT {hasStatus} OR c.status = {status}) AND (NOT {hasRep} OR c.rep_id = {rep}) AND (NOT {hasFrom} OR c.expense_date >= {from}) AND (NOT {hasTo} OR c.expense_date <= {to})
              AND (CASE WHEN {hasOnly} THEN c.rep_id = {only}
                        ELSE ({allAreas} OR EXISTS (SELECT 1 FROM rep_area ra WHERE ra.rep_id = c.rep_id AND ra.ended_at IS NULL AND ra.area_id = ANY({areas}))) END)
            """).SingleAsync(ct);
        var rows = await db.Database.SqlQueryRaw<ExpenseView>(Select + """
             WHERE ({0} = false OR c.status = {1}) AND ({2} = false OR c.rep_id = {3}) AND ({4} = false OR c.expense_date >= {5}) AND ({6} = false OR c.expense_date <= {7})
               AND (CASE WHEN {8} THEN c.rep_id = {9}
                         ELSE ({10} OR EXISTS (SELECT 1 FROM rep_area ra WHERE ra.rep_id = c.rep_id AND ra.ended_at IS NULL AND ra.area_id = ANY({11}))) END)
             ORDER BY (c.status = 'submitted') DESC, c.expense_date DESC, c.created_at DESC, c.id OFFSET {12} LIMIT {13}
            """, hasStatus, status, hasRep, rep, hasFrom, from, hasTo, to, hasOnly, only, allAreas, areas, q.Skip, q.Take).ToListAsync(ct);
        return new ExpensePage(rows, totals.Total, totals.Amount);
    }

    private sealed class TotalRow { public int Total { get; set; } public decimal Amount { get; set; } }

    public async Task<ExpenseOutcome> DecideAsync(Guid id, bool approve, Guid by, string? reason, AuditRecord audit, CancellationToken ct = default)
    {
        var status = approve ? "approved" : "rejected";
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var n = await db.Database.ExecuteSqlAsync($"UPDATE expense_claim SET status = {status}, decided_by = {by}, decided_at = now(), reject_reason = {reason} WHERE id = {id} AND status = 'submitted'", ct);
        if (n == 0)
            return await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM expense_claim WHERE id = {id}""").SingleAsync(ct) > 0 ? ExpenseOutcome.NotSubmitted : ExpenseOutcome.NotFound;
        db.AuditLog.Add(EfAdminStore.ToRow(audit));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return ExpenseOutcome.Ok;
    }

    public async Task<IReadOnlyList<Guid>> RepAreasAsync(Guid repId, CancellationToken ct = default) =>
        await db.Database.SqlQuery<Guid>($"""SELECT area_id AS "Value" FROM rep_area WHERE rep_id = {repId} AND ended_at IS NULL""").ToListAsync(ct);
}
