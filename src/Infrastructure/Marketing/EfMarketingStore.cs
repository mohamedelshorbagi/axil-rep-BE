using AxilRep.Application.Admin;
using AxilRep.Application.Marketing;
using AxilRep.Infrastructure.Admin;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Infrastructure.Marketing;

/// <summary>Marketing requests, spend, monthly linked-pharmacy sales and the ROI inputs in PostgreSQL. Each write is one transaction with its audit record.</summary>
public sealed class EfMarketingStore(AxilDbContext db) : IMarketingStore
{
    private sealed class Row
    {
        public Guid Id { get; set; }
        public Guid RepId { get; set; }
        public string RepName { get; set; } = "";
        public Guid DoctorId { get; set; }
        public string DoctorName { get; set; } = "";
        public Guid? DoctorAreaId { get; set; }
        public string Activity { get; set; } = "";
        public string? Details { get; set; }
        public DateOnly? PlannedDate { get; set; }
        public decimal RequestedAmount { get; set; }
        public string Status { get; set; } = "";
        public Guid? DecidedBy { get; set; }
        public DateTimeOffset? DecidedAt { get; set; }
        public string? RejectReason { get; set; }
        public decimal SpentTotal { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
    }

    private static MarketingRequestView ToView(Row r) => new(r.Id, r.RepId, r.RepName, r.DoctorId, r.DoctorName, r.DoctorAreaId, r.Activity, r.Details, r.PlannedDate, r.RequestedAmount,
        r.Status, r.DecidedBy, r.DecidedAt, r.RejectReason, r.SpentTotal, r.CreatedAt);

    public async Task<DoctorRef?> GetDoctorAsync(Guid doctorId, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQuery<DoctorRef>($"""
            SELECT d.id AS "Id", d.area_id AS "AreaId", a.rep_id AS "RepId", d.active AS "Active" FROM doctor d
            LEFT JOIN doctor_assignment a ON a.doctor_id = d.id AND a.ended_at IS NULL WHERE d.id = {doctorId}
            """).ToListAsync(ct);
        return rows.Count == 0 ? null : rows[0];
    }

    public async Task<Guid> CreateRequestAsync(Guid repId, MarketingRequestInput i, AuditRecord audit, CancellationToken ct = default)
    {
        var id = Guid.NewGuid();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var n = await db.Database.ExecuteSqlAsync($"""
            INSERT INTO marketing_request (id, rep_id, doctor_id, activity, details, planned_date, requested_amount, client_request_id)
            VALUES ({id}, {repId}, {i.DoctorId}, {i.Activity}, {i.Details}, {i.PlannedDate}, {i.RequestedAmount}, {i.ClientRequestId})
            ON CONFLICT (client_request_id) DO NOTHING
            """, ct);
        if (n == 0)
        {
            // an offline retry: return what was stored the first time
            return await db.Database.SqlQuery<Guid>($"""SELECT id AS "Value" FROM marketing_request WHERE client_request_id = {i.ClientRequestId}""").SingleAsync(ct);
        }
        db.AuditLog.Add(EfAdminStore.ToRow(audit with { EntityId = id.ToString() }));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return id;
    }

    private const string Select = """
        SELECT r.id AS "Id", r.rep_id AS "RepId", ru.full_name AS "RepName", r.doctor_id AS "DoctorId", d.full_name AS "DoctorName", d.area_id AS "DoctorAreaId",
               r.activity AS "Activity", r.details AS "Details", r.planned_date AS "PlannedDate", r.requested_amount AS "RequestedAmount", r.status AS "Status",
               r.decided_by AS "DecidedBy", r.decided_at AS "DecidedAt", r.reject_reason AS "RejectReason",
               COALESCE((SELECT sum(s.amount) FROM marketing_spend s WHERE s.request_id = r.id), 0) AS "SpentTotal", r.created_at AS "CreatedAt"
        FROM marketing_request r JOIN doctor d ON d.id = r.doctor_id JOIN app_user ru ON ru.id = r.rep_id
        """;

    public async Task<MarketingRequestView?> GetRequestAsync(Guid id, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQueryRaw<Row>(Select + " WHERE r.id = {0}", id).ToListAsync(ct);
        return rows.Count == 0 ? null : ToView(rows[0]);
    }

    public async Task<MarketingPage> ListRequestsAsync(MarketingQuery q, MarketingFilter f, CancellationToken ct = default)
    {
        var hasStatus = q.Status is not null; var status = q.Status ?? "";
        var hasDoctor = q.DoctorId is not null; var doctor = q.DoctorId ?? Guid.Empty;
        var hasRep = q.RepId is not null; var rep = q.RepId ?? Guid.Empty;
        var hasOnly = f.OnlyRep is not null; var only = f.OnlyRep ?? Guid.Empty;
        var allAreas = f.Areas is null; var areas = (f.Areas ?? []).ToArray();
        var total = await db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM marketing_request r JOIN doctor d ON d.id = r.doctor_id
            WHERE (NOT {hasStatus} OR r.status = {status}) AND (NOT {hasDoctor} OR r.doctor_id = {doctor}) AND (NOT {hasRep} OR r.rep_id = {rep})
              AND (CASE WHEN {hasOnly} THEN r.rep_id = {only} ELSE ({allAreas} OR d.area_id = ANY({areas})) END)
            """).SingleAsync(ct);
        var rows = await db.Database.SqlQueryRaw<Row>(Select + """
             WHERE ({0} = false OR r.status = {1}) AND ({2} = false OR r.doctor_id = {3}) AND ({4} = false OR r.rep_id = {5})
               AND (CASE WHEN {6} THEN r.rep_id = {7} ELSE ({8} OR d.area_id = ANY({9})) END)
             ORDER BY (r.status = 'pending') DESC, r.created_at DESC, r.id OFFSET {10} LIMIT {11}
            """, hasStatus, status, hasDoctor, doctor, hasRep, rep, hasOnly, only, allAreas, areas, q.Skip, q.Take).ToListAsync(ct);
        return new MarketingPage(rows.Select(ToView).ToList(), total);
    }

    private async Task<DecideOutcome> MoveAsync(Guid id, string status, Guid? by, string? reason, AuditRecord audit, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var n = await db.Database.ExecuteSqlAsync($"""
            UPDATE marketing_request SET status = {status}, decided_by = {by}, decided_at = CASE WHEN {status} = 'cancelled' THEN NULL ELSE now() END, reject_reason = {reason}
            WHERE id = {id} AND status = 'pending'
            """, ct);
        if (n == 0)
        {
            var exists = await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM marketing_request WHERE id = {id}""").SingleAsync(ct) > 0;
            return exists ? DecideOutcome.NotPending : DecideOutcome.NotFound;
        }
        db.AuditLog.Add(EfAdminStore.ToRow(audit));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return DecideOutcome.Ok;
    }

    public Task<DecideOutcome> DecideAsync(Guid id, bool approve, Guid by, string? reason, AuditRecord audit, CancellationToken ct = default) =>
        MoveAsync(id, approve ? "approved" : "rejected", by, reason, audit, ct);

    public Task<DecideOutcome> CancelAsync(Guid id, AuditRecord audit, CancellationToken ct = default) => MoveAsync(id, "cancelled", null, null, audit, ct);

    public async Task<bool> AddSpendAsync(Guid requestId, SpendInput i, Guid by, AuditRecord audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO marketing_spend (request_id, amount, spent_on, receipt_file_id, note, recorded_by) VALUES ({requestId}, {i.Amount}, {i.SpentOn}, {i.ReceiptFileId}, {i.Note}, {by})
                """, ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation) { return false; }
        db.AuditLog.Add(EfAdminStore.ToRow(audit));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<IReadOnlyList<SpendView>> SpendsAsync(Guid requestId, CancellationToken ct = default) =>
        await db.Database.SqlQuery<SpendView>($"""
            SELECT id AS "Id", request_id AS "RequestId", amount AS "Amount", spent_on AS "SpentOn", receipt_file_id AS "ReceiptFileId", note AS "Note", created_at AS "CreatedAt"
            FROM marketing_spend WHERE request_id = {requestId} ORDER BY spent_on, created_at, id
            """).ToListAsync(ct);

    private sealed class CodeRow { public string Code { get; set; } = ""; public Guid Id { get; set; } public Guid? AreaId { get; set; } }

    public async Task<IReadOnlyDictionary<string, PharmacyCodeRef>> ResolvePharmaciesAsync(IReadOnlyList<string> codes, CancellationToken ct = default)
    {
        var lower = codes.Select(c => c.ToLowerInvariant()).ToArray();
        var rows = await db.Database.SqlQuery<CodeRow>($"""SELECT system_code AS "Code", id AS "Id", area_id AS "AreaId" FROM pharmacy WHERE lower(system_code) = ANY({lower})""").ToListAsync(ct);
        return rows.ToDictionary(r => r.Code, r => new PharmacyCodeRef(r.Id, r.AreaId), StringComparer.OrdinalIgnoreCase);
    }

    public async Task<int> UpsertSalesAsync(IReadOnlyList<SalesImportRow> rows, Guid by, AuditRecord audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        foreach (var r in rows)
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO linked_pharmacy_sales (pharmacy_id, month, amount, uploaded_by) VALUES ({r.PharmacyId}, {r.Month}, {r.Amount}, {by})
                ON CONFLICT (pharmacy_id, month) DO UPDATE SET amount = EXCLUDED.amount, uploaded_by = EXCLUDED.uploaded_by
                """, ct);
        db.AuditLog.Add(EfAdminStore.ToRow(audit));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return rows.Count;
    }

    public async Task<RoiData> RoiDataAsync(RoiPeriod p, MarketingFilter f, CancellationToken ct = default)
    {
        var from = p.From; var toEnd = p.To.AddMonths(1); var to = p.To; var pf = p.PrevFrom; var pt = p.PrevTo;
        var allAreas = f.Areas is null; var areas = (f.Areas ?? []).ToArray();
        var hasRep = f.OnlyRep is not null; var rep = f.OnlyRep ?? Guid.Empty;
        // doctors with an approved request in the scope; sales are summed over each doctor's linked pharmacies (each pharmacy once per doctor)
        var doctors = await db.Database.SqlQuery<DoctorRoiData>($"""
            SELECT d.id AS "DoctorId", d.full_name AS "DoctorName", a.rep_id AS "RepId", u.full_name AS "RepName",
              COALESCE((SELECT sum(s.amount) FROM marketing_spend s JOIN marketing_request r ON r.id = s.request_id WHERE r.doctor_id = d.id AND s.spent_on >= {from} AND s.spent_on < {toEnd}), 0) AS "Cost",
              COALESCE((SELECT sum(l.amount) FROM doctor_pharmacy dp JOIN linked_pharmacy_sales l ON l.pharmacy_id = dp.pharmacy_id WHERE dp.doctor_id = d.id AND l.month BETWEEN {from} AND {to}), 0) AS "CurrentSales",
              COALESCE((SELECT sum(l.amount) FROM doctor_pharmacy dp JOIN linked_pharmacy_sales l ON l.pharmacy_id = dp.pharmacy_id WHERE dp.doctor_id = d.id AND l.month BETWEEN {pf} AND {pt}), 0) AS "PreviousSales"
            FROM doctor d LEFT JOIN doctor_assignment a ON a.doctor_id = d.id AND a.ended_at IS NULL LEFT JOIN app_user u ON u.id = a.rep_id
            WHERE EXISTS (SELECT 1 FROM marketing_request r WHERE r.doctor_id = d.id AND r.status = 'approved')
              AND ({allAreas} OR d.area_id = ANY({areas})) AND (NOT {hasRep} OR a.rep_id = {rep})
            """).ToListAsync(ct);
        var pharmacies = await db.Database.SqlQuery<RepPharmacySales>($"""
            SELECT x.rep_id AS "RepId", x.rep_name AS "RepName", x.pharmacy_id AS "PharmacyId",
              COALESCE((SELECT sum(l.amount) FROM linked_pharmacy_sales l WHERE l.pharmacy_id = x.pharmacy_id AND l.month BETWEEN {from} AND {to}), 0) AS "CurrentSales",
              COALESCE((SELECT sum(l.amount) FROM linked_pharmacy_sales l WHERE l.pharmacy_id = x.pharmacy_id AND l.month BETWEEN {pf} AND {pt}), 0) AS "PreviousSales"
            FROM (SELECT DISTINCT a.rep_id, u.full_name AS rep_name, dp.pharmacy_id
                  FROM doctor d JOIN doctor_assignment a ON a.doctor_id = d.id AND a.ended_at IS NULL JOIN app_user u ON u.id = a.rep_id JOIN doctor_pharmacy dp ON dp.doctor_id = d.id
                  WHERE EXISTS (SELECT 1 FROM marketing_request r WHERE r.doctor_id = d.id AND r.status = 'approved')
                    AND ({allAreas} OR d.area_id = ANY({areas})) AND (NOT {hasRep} OR a.rep_id = {rep})) x
            ORDER BY x.rep_name, x.pharmacy_id
            """).ToListAsync(ct);
        return new RoiData(doctors, pharmacies);
    }
}
