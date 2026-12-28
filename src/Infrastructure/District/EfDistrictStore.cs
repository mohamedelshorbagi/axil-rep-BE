using AxilRep.Application.Admin;
using AxilRep.Application.District;
using AxilRep.Infrastructure.Admin;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

// Raw SQL here only splices constant fragments (the company time zone expression); every value is passed as a parameter.
#pragma warning disable EF1002, EF1003

namespace AxilRep.Infrastructure.District;

/// <summary>Raw SQL for the district manager screens. Visit days use the time the rep recorded (device time, else the server time) in the company time zone.</summary>
public sealed class EfDistrictStore(AxilDbContext db) : IDistrictStore
{
    private static readonly string VisitDay = LocalTime.Day("coalesce(v.device_time, v.created_at)");
    /// <summary>When an order was delivered: its delivered history row, else its last change.</summary>
    private static readonly string DeliveredDay = LocalTime.Day("coalesce((SELECT max(h.created_at) FROM order_status_history h WHERE h.order_id = o.id AND h.to_status = 'delivered'), o.updated_at)");

    private sealed record CountRow(int Value);

    public async Task<string> LocaleAsync(Guid userId, CancellationToken ct = default) =>
        (await db.Database.SqlQuery<string>($"""SELECT locale AS "Value" FROM app_user WHERE id = {userId}""").ToListAsync(ct)).FirstOrDefault() ?? "en";

    public async Task<string> TimeZoneAsync(CancellationToken ct = default) =>
        await db.Database.SqlQueryRaw<string>($"""SELECT {LocalTime.Zone} AS "Value" """).SingleAsync(ct);

    public async Task<IReadOnlyList<TeamRep>> TeamAsync(Guid managerId, bool global, CancellationToken ct = default) =>
        await db.Database.SqlQuery<TeamRep>($"""
            WITH RECURSIVE below AS (
                SELECT id FROM app_user WHERE manager_id = {managerId}
                UNION SELECT u.id FROM app_user u JOIN below b ON u.manager_id = b.id)
            SELECT u.id AS "Id", u.full_name AS "Name", u.last_sync_at AS "LastSync"
            FROM app_user u
            WHERE u.is_active AND u.id <> {managerId}
              AND EXISTS (SELECT 1 FROM user_role ur JOIN role r ON r.id = ur.role_id WHERE ur.user_id = u.id AND r.code = 'medical_rep')
              AND ({global} OR u.id IN (SELECT id FROM below))
            ORDER BY u.full_name, u.id
            """).ToListAsync(ct);

    // ---- sample allocation
    public async Task<IReadOnlyList<SampleProduct>> SampleProductsAsync(bool arabic, CancellationToken ct = default) =>
        await db.Database.SqlQuery<SampleProduct>($"""
            SELECT id AS "Id", code AS "Code", CASE WHEN {arabic} THEN name_ar ELSE name_en END AS "Name" FROM product WHERE active ORDER BY name_en, code
            """).ToListAsync(ct);

    public async Task<IReadOnlyList<AllocationCell>> AllocationsAsync(DateOnly month, Guid[] reps, CancellationToken ct = default) =>
        await db.Database.SqlQuery<AllocationCell>($"""
            SELECT rep_id AS "RepId", product_id AS "ProductId", units AS "Units" FROM sample_allocation WHERE month = {month} AND rep_id = ANY({reps})
            """).ToListAsync(ct);

    public async Task<IReadOnlyList<AllocationBatch>> BatchesAsync(CancellationToken ct = default) =>
        await db.Database.SqlQuery<AllocationBatch>($"""
            SELECT product_id AS "ProductId", batch_no AS "Batch", expiry_date AS "Expiry", units AS "Available" FROM stock_batch WHERE units > 0 ORDER BY product_id, expiry_date, batch_no
            """).ToListAsync(ct);

    public async Task<int> CountActiveProductsAsync(Guid[] ids, CancellationToken ct = default) =>
        await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM product WHERE active AND id = ANY({ids})""").SingleAsync(ct);

    public async Task SaveAllocationsAsync(DateOnly month, IReadOnlyList<AllocationRow> rows, Guid by, AuditRecord audit, CancellationToken ct = default)
    {
        var reps = rows.Select(r => r.RepId).ToArray(); var products = rows.Select(r => r.ProductId).ToArray(); var units = rows.Select(r => r.Units).ToArray();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO sample_allocation (month, rep_id, product_id, units, set_by)
            SELECT {month}, t.r, t.p, t.u, {by} FROM unnest({reps}::uuid[], {products}::uuid[], {units}::int[]) AS t(r, p, u)
            ON CONFLICT (month, rep_id, product_id) DO UPDATE SET units = EXCLUDED.units, set_by = EXCLUDED.set_by
            """, ct);
        db.AuditLog.Add(EfAdminStore.ToRow(audit)); await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
    }

    // ---- sample requests and report
    private const string RequestSelect = """
        SELECT s.id AS "Id", s.rep_id AS "RepId", u.full_name AS "RepName", s.product_id AS "ProductId", CASE WHEN {0} THEN p.name_ar ELSE p.name_en END AS "ProductName",
               s.units AS "Units", s.reason AS "Reason", coalesce(b.units, 0) AS "LeftInBag", s.status AS "Status", s.decided_at AS "DecidedAt", s.reject_reason AS "RejectReason"
        FROM sample_request s JOIN app_user u ON u.id = s.rep_id JOIN product p ON p.id = s.product_id
        LEFT JOIN sample_balance b ON b.rep_id = s.rep_id AND b.product_id = s.product_id
        """;

    public async Task<SampleRequestPage> SampleRequestsAsync(Guid[] reps, string? status, int skip, int take, bool arabic, CancellationToken ct = default)
    {
        var total = await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM sample_request WHERE rep_id = ANY({reps}) AND ({status}::text IS NULL OR status = {status})""").SingleAsync(ct);
        var rows = await db.Database.SqlQueryRaw<SampleRequestView>(RequestSelect + """
             WHERE s.rep_id = ANY({1}) AND ({2}::text IS NULL OR s.status = {2}) ORDER BY (s.status = 'pending') DESC, s.created_at DESC, s.id OFFSET {3} LIMIT {4}
            """, arabic, reps, (object?)status ?? DBNull.Value, skip, take).ToListAsync(ct);
        return new SampleRequestPage(rows, total);
    }

    public async Task<SampleRequestView?> SampleRequestAsync(Guid id, bool arabic, CancellationToken ct = default) =>
        (await db.Database.SqlQueryRaw<SampleRequestView>(RequestSelect + " WHERE s.id = {1}", arabic, id).ToListAsync(ct)).FirstOrDefault();

    public async Task<DecideOutcome> DecideSampleRequestAsync(Guid id, bool approve, string? reason, Guid by, AuditRecord audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var rejectReason = approve ? null : reason;
        var n = await db.Database.ExecuteSqlAsync($"""
            UPDATE sample_request SET status = CASE WHEN {approve} THEN 'approved' ELSE 'rejected' END, decided_by = {by}, decided_at = now(), reject_reason = {rejectReason}
            WHERE id = {id} AND status = 'pending'
            """, ct);
        if (n == 0)
            return await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM sample_request WHERE id = {id}""").SingleAsync(ct) > 0 ? DecideOutcome.AlreadyDecided : DecideOutcome.NotFound;
        if (approve)
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO sample_movement (rep_id, product_id, type, units, user_id, note, sample_request_id)
                SELECT rep_id, product_id, 'allocation', units, {by}, 'Sample request approved', id FROM sample_request WHERE id = {id}
                """, ct);
        db.AuditLog.Add(EfAdminStore.ToRow(audit)); await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return DecideOutcome.Ok;
    }

    private sealed record ReportRepRow(Guid RepId, string RepName, int Units, int Doctors, int Visits, int Signed);

    public async Task<SamplesReport> SamplesReportAsync(Guid[] reps, DateOnly from, DateOnly to, bool arabic, CancellationToken ct = default)
    {
        var products = await db.Database.SqlQueryRaw<ReportProduct>($$"""
            SELECT vs.product_id AS "ProductId", CASE WHEN {3} THEN p.name_ar ELSE p.name_en END AS "Name", sum(vs.units)::int AS "Units"
            FROM visit_sample vs JOIN visit v ON v.id = vs.visit_id JOIN product p ON p.id = vs.product_id
            WHERE v.rep_id = ANY({0}) AND {{VisitDay}} BETWEEN {1} AND {2}
            GROUP BY vs.product_id, p.name_ar, p.name_en ORDER BY 3 DESC, 2
            """, reps, from, to, arabic).ToListAsync(ct);
        var byRep = await db.Database.SqlQueryRaw<ReportRepRow>($$"""
            WITH given AS (
                SELECT v.id, v.rep_id, v.doctor_id, v.signature_file_id, (SELECT sum(units) FROM visit_sample WHERE visit_id = v.id) AS units
                FROM visit v WHERE v.rep_id = ANY({0}) AND {{VisitDay}} BETWEEN {1} AND {2} AND EXISTS (SELECT 1 FROM visit_sample WHERE visit_id = v.id))
            SELECT u.id AS "RepId", u.full_name AS "RepName", coalesce(sum(g.units), 0)::int AS "Units", count(DISTINCT g.doctor_id)::int AS "Doctors",
                   count(g.id)::int AS "Visits", count(g.id) FILTER (WHERE g.signature_file_id IS NOT NULL)::int AS "Signed"
            FROM app_user u LEFT JOIN given g ON g.rep_id = u.id
            WHERE u.id = ANY({0}) GROUP BY u.id, u.full_name ORDER BY 3 DESC, 2
            """, reps, from, to).ToListAsync(ct);
        return new SamplesReport(from, to, products,
            byRep.Select(r => new ReportRep(r.RepId, r.RepName, r.Units, r.Doctors, DistrictService.Pct(r.Signed, r.Visits) ?? 0)).ToList());
    }

    // ---- pharmacies
    public async Task<IReadOnlyList<PharmacyArea>> AreasAsync(bool arabic, CancellationToken ct = default) =>
        await db.Database.SqlQuery<PharmacyArea>($"""
            SELECT a.id AS "Id", CASE WHEN {arabic} THEN a.name_ar ELSE a.name_en END AS "Name", coalesce(CASE WHEN {arabic} THEN g.name_ar ELSE g.name_en END, '') AS "Governorate"
            FROM area a LEFT JOIN area g ON g.id = a.parent_id
            WHERE a.active AND NOT EXISTS (SELECT 1 FROM area c WHERE c.parent_id = a.id AND c.active)
            ORDER BY 3, 2
            """).ToListAsync(ct);

    private sealed record PharmacyRow(Guid Id, string SystemCode, string Name, string? AreaName, string? Governorate, string? Address, string? AddedBy, string? Phone,
        bool AppRegistered, string[] Doctors, decimal? LastMonthSales);

    private static readonly string PharmacySelect = $$"""
        SELECT ph.id AS "Id", ph.system_code AS "SystemCode", ph.name AS "Name", CASE WHEN {0} THEN a.name_ar ELSE a.name_en END AS "AreaName",
               CASE WHEN {0} THEN g.name_ar ELSE g.name_en END AS "Governorate", ph.address AS "Address", ab.full_name AS "AddedBy", ph.phone AS "Phone",
               ph.app_registered AS "AppRegistered",
               ARRAY(SELECT d.full_name FROM doctor_pharmacy dp JOIN doctor d ON d.id = dp.doctor_id AND d.active WHERE dp.pharmacy_id = ph.id ORDER BY d.full_name) AS "Doctors",
               (SELECT sum(coalesce(ol.qty_accepted, ol.qty_requested) * ol.unit_net_price) FROM customer_order o JOIN order_line ol ON ol.order_id = o.id
                 WHERE o.pharmacy_id = ph.id AND o.status = 'delivered'
                   AND {{DeliveredDay}} >= (date_trunc('month', {{LocalTime.Day("now()")}}) - interval '1 month')::date
                   AND {{DeliveredDay}} < date_trunc('month', {{LocalTime.Day("now()")}})::date) AS "LastMonthSales"
        FROM pharmacy ph LEFT JOIN area a ON a.id = ph.area_id LEFT JOIN area g ON g.id = a.parent_id LEFT JOIN app_user ab ON ab.id = ph.added_by
        """;

    private static LinkedPharmacy Map(PharmacyRow r) => new(r.Id, r.SystemCode, r.Name, r.AreaName, r.Governorate, r.Address, r.AddedBy, r.Phone, r.AppRegistered, r.Doctors, r.LastMonthSales);

    /// <summary>A LIKE pattern that matches the text anywhere, with % _ and \ taken literally.</summary>
    private static string? Like(string? s) => s is null ? null : "%" + s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";

    public async Task<LinkedPharmacyPage> LinkedAsync(Guid[]? reps, Guid caller, string? search, int skip, int take, bool arabic, CancellationToken ct = default)
    {
        var all = reps is null; var team = reps ?? []; var like = (object?)Like(search) ?? DBNull.Value;
        const string where = """
             WHERE ph.active
               AND (@ALL OR ph.id IN (SELECT pharmacy_id FROM rep_linked_pharmacy WHERE rep_id = ANY(@TEAM)) OR ph.added_by = @CALLER OR ph.added_by = ANY(@TEAM))
               AND (@LIKE::text IS NULL OR ph.name ILIKE @LIKE OR ph.system_code ILIKE @LIKE OR coalesce(ph.phone, '') ILIKE @LIKE)
            """;
        static string Where(int first) => where.Replace("@ALL", $"{{{first}}}").Replace("@TEAM", $"{{{first + 1}}}").Replace("@CALLER", $"{{{first + 2}}}").Replace("@LIKE", $"{{{first + 3}}}");
        var total = await db.Database.SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM pharmacy ph" + Where(0), all, team, caller, like).SingleAsync(ct);
        var rows = await db.Database.SqlQueryRaw<PharmacyRow>(PharmacySelect + Where(1) + " ORDER BY ph.name, ph.id OFFSET {5} LIMIT {6}",
            arabic, all, team, caller, like, skip, take).ToListAsync(ct);
        return new LinkedPharmacyPage(rows.Select(Map).ToList(), total);
    }

    public async Task<LinkedPharmacy?> PharmacyAsync(Guid id, bool arabic, CancellationToken ct = default) =>
        (await db.Database.SqlQueryRaw<PharmacyRow>(PharmacySelect + " WHERE ph.id = {1}", arabic, id).ToListAsync(ct)).Select(Map).FirstOrDefault();

    public async Task<(AddPharmacyOutcome Outcome, Guid Id)> AddPharmacyAsync(NewPharmacy p, Guid by, AuditRecord audit, CancellationToken ct = default)
    {
        if (await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM area WHERE id = {p.AreaId} AND active""").SingleAsync(ct) == 0) return (AddPharmacyOutcome.UnknownArea, Guid.Empty);
        var id = Guid.NewGuid();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO pharmacy (id, system_code, name, area_id, address, phone, added_by) VALUES ({id}, next_pharmacy_code(), {p.Name}, {p.AreaId}, {p.Address}, {p.Phone}, {by})
            """, ct);
        db.AuditLog.Add(EfAdminStore.ToRow(audit with { EntityId = id.ToString() })); await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return (AddPharmacyOutcome.Ok, id);
    }

    // ---- dashboard
    public async Task<IReadOnlyList<RepPeriod>> RepPeriodAsync(Guid[] reps, DateOnly from, DateOnly to, DateOnly through, CancellationToken ct = default) =>
        await db.Database.SqlQueryRaw<RepPeriod>($$"""
            WITH planned AS (
                SELECT wp.rep_id, pi.id FROM plan_item pi JOIN weekly_plan wp ON wp.id = pi.plan_id
                WHERE wp.status = 'approved' AND pi.cancelled_at IS NULL AND wp.rep_id = ANY({0}) AND pi.day BETWEEN {1} AND {3}),
            vis AS (SELECT v.id, v.rep_id, v.doctor_id, v.plan_item_id FROM visit v WHERE v.rep_id = ANY({0}) AND {{VisitDay}} BETWEEN {1} AND {2}),
            mine AS (SELECT a.rep_id, a.doctor_id FROM doctor_assignment a JOIN doctor d ON d.id = a.doctor_id AND d.active WHERE a.rep_id = ANY({0}) AND a.ended_at IS NULL)
            SELECT r.id AS "RepId",
                   (SELECT count(*) FROM planned p WHERE p.rep_id = r.id)::int AS "Planned",
                   (SELECT count(*) FROM planned p WHERE p.rep_id = r.id AND EXISTS (SELECT 1 FROM visit x WHERE x.plan_item_id = p.id))::int AS "Done",
                   (SELECT count(*) FROM mine m WHERE m.rep_id = r.id)::int AS "Doctors",
                   (SELECT count(*) FROM mine m WHERE m.rep_id = r.id AND EXISTS (SELECT 1 FROM vis WHERE vis.rep_id = r.id AND vis.doctor_id = m.doctor_id))::int AS "Covered",
                   (SELECT count(*) FROM vis WHERE vis.rep_id = r.id AND vis.plan_item_id IS NULL)::int AS "OffSchedule",
                   (SELECT coalesce(sum(vs.units), 0) FROM vis JOIN visit_sample vs ON vs.visit_id = vis.id WHERE vis.rep_id = r.id)::int AS "Samples"
            FROM unnest({0}::uuid[]) AS r(id)
            """, reps, from, to, through).ToListAsync(ct);

    public async Task<int> ProductsGivenAsync(Guid[] reps, DateOnly from, DateOnly to, CancellationToken ct = default) =>
        await db.Database.SqlQueryRaw<int>($$"""
            SELECT count(DISTINCT vs.product_id)::int AS "Value" FROM visit_sample vs JOIN visit v ON v.id = vs.visit_id WHERE v.rep_id = ANY({0}) AND {{VisitDay}} BETWEEN {1} AND {2}
            """, reps, from, to).SingleAsync(ct);

    public async Task<int> PendingSampleRequestsAsync(Guid[] reps, CancellationToken ct = default) =>
        await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM sample_request WHERE status = 'pending' AND rep_id = ANY({reps})""").SingleAsync(ct);

    public async Task<IReadOnlyList<DayFigure>> VisitsPerDayAsync(Guid[] reps, DateOnly from, DateOnly through, CancellationToken ct = default) =>
        await db.Database.SqlQuery<DayFigure>($"""
            SELECT pi.day AS "Day", count(*)::int AS "Planned", count(*) FILTER (WHERE EXISTS (SELECT 1 FROM visit x WHERE x.plan_item_id = pi.id))::int AS "Done"
            FROM plan_item pi JOIN weekly_plan wp ON wp.id = pi.plan_id
            WHERE wp.status = 'approved' AND pi.cancelled_at IS NULL AND wp.rep_id = ANY({reps}) AND pi.day BETWEEN {from} AND {through}
            GROUP BY pi.day ORDER BY pi.day
            """).ToListAsync(ct);

    public async Task<IReadOnlyList<ClassCoverage>> CoverageByClassAsync(Guid[] reps, DateOnly from, DateOnly to, CancellationToken ct = default) =>
        await db.Database.SqlQueryRaw<ClassCoverage>($$"""
            SELECT coalesce(cc.code, '-') AS "ClassCode",
                   count(*) FILTER (WHERE EXISTS (SELECT 1 FROM visit v WHERE v.rep_id = a.rep_id AND v.doctor_id = a.doctor_id AND {{VisitDay}} BETWEEN {1} AND {2}))::int AS "Covered",
                   count(*)::int AS "Total"
            FROM doctor_assignment a JOIN doctor d ON d.id = a.doctor_id AND d.active LEFT JOIN customer_class cc ON cc.id = d.class_id
            WHERE a.rep_id = ANY({0}) AND a.ended_at IS NULL
            GROUP BY coalesce(cc.code, '-') ORDER BY 1
            """, reps, from, to).ToListAsync(ct);

    private static readonly string SoldByLine = $$"""
        sold AS (
            SELECT p.line_id, sum(coalesce(ol.qty_accepted, ol.qty_requested) * ol.unit_net_price) AS v
            FROM customer_order o JOIN order_line ol ON ol.order_id = o.id JOIN product p ON p.id = ol.product_id
            WHERE o.status = 'delivered' AND o.pharmacy_id IN (SELECT pharmacy_id FROM rep_linked_pharmacy WHERE rep_id = ANY({0}))
              AND {{DeliveredDay}} BETWEEN {1} AND {2}
            GROUP BY p.line_id)
        """;

    public async Task<IReadOnlyList<SalesLine>> LineSalesAsync(Guid[] reps, DateOnly from, DateOnly to, bool arabic, CancellationToken ct = default) =>
        await db.Database.SqlQueryRaw<SalesLine>($$"""
            WITH {{SoldByLine}},
            tgt AS (
                SELECT t.product_line_id AS line_id, sum(t.amount) AS v FROM product_line_target t JOIN target_period tp ON tp.id = t.period_id
                WHERE t.rep_id = ANY({0}) AND tp.period_start <= {2} AND tp.period_end >= {1} GROUP BY t.product_line_id)
            SELECT CASE WHEN {3} THEN l.name_ar ELSE l.name_en END AS "Name", coalesce(sold.v, 0) AS "Actual", coalesce(tgt.v, 0) AS "Target"
            FROM product_line l LEFT JOIN sold ON sold.line_id = l.id LEFT JOIN tgt ON tgt.line_id = l.id
            WHERE l.active OR sold.v IS NOT NULL OR tgt.v IS NOT NULL
            ORDER BY l.sort_order, l.name_en
            """, reps, from, to, arabic).ToListAsync(ct);

    public async Task<decimal> SalesAsync(Guid[] reps, DateOnly from, DateOnly to, CancellationToken ct = default) =>
        await db.Database.SqlQueryRaw<decimal>($"""WITH {SoldByLine} SELECT coalesce(sum(v), 0) AS "Value" FROM sold""", reps, from, to).SingleAsync(ct);

    public async Task<int> WeekStartDayAsync(CancellationToken ct = default)
    {
        var v = (await db.Database.SqlQuery<string>($"""SELECT trim(both '"' from value::text) AS "Value" FROM company_setting WHERE key = 'planning.week_start_day'""").ToListAsync(ct)).FirstOrDefault();
        return int.TryParse(v, out var d) && d is >= 1 and <= 7 ? d : 7;
    }

    public async Task<IReadOnlyList<PlanState>> WeekPlansAsync(Guid[] reps, DateOnly weekStart, CancellationToken ct = default) =>
        await db.Database.SqlQuery<PlanState>($"""
            SELECT wp.rep_id AS "RepId", wp.status AS "Status", (SELECT count(*) FROM plan_item pi WHERE pi.plan_id = wp.id AND pi.cancelled_at IS NULL)::int AS "Visits"
            FROM weekly_plan wp WHERE wp.week_start = {weekStart} AND wp.rep_id = ANY({reps})
            """).ToListAsync(ct);

    public async Task<IReadOnlyList<WaitingItem>> WaitingAsync(Guid manager, Guid[] reps, bool arabic, int take, CancellationToken ct = default) =>
        await db.Database.SqlQuery<WaitingItem>($"""
            SELECT "Kind", "RepName", "Text", "Link" FROM (
                SELECT 'plan' AS "Kind", u.full_name AS "RepName", to_char(wp.week_start, 'YYYY-MM-DD') AS "Text", '/plans/' || wp.id AS "Link", wp.submitted_at AS at
                FROM weekly_plan wp JOIN app_user u ON u.id = wp.rep_id WHERE wp.status = 'submitted' AND wp.rep_id = ANY({reps})
                UNION ALL
                SELECT 'expense', u.full_name, (CASE WHEN {arabic} THEN t.name_ar ELSE t.name_en END) || ' ' || e.amount::text, '/expenses', e.created_at
                FROM expense_claim e JOIN app_user u ON u.id = e.rep_id JOIN expense_type t ON t.id = e.expense_type_id WHERE e.status = 'submitted' AND e.rep_id = ANY({reps})
                UNION ALL
                SELECT 'marketing', u.full_name, m.activity, '/marketing', m.created_at
                FROM marketing_request m JOIN app_user u ON u.id = m.rep_id WHERE m.status = 'pending' AND m.rep_id = ANY({reps})
                UNION ALL
                SELECT 'samples', u.full_name, s.units::text || ' x ' || (CASE WHEN {arabic} THEN p.name_ar ELSE p.name_en END), '/samples/requests', s.created_at
                FROM sample_request s JOIN app_user u ON u.id = s.rep_id JOIN product p ON p.id = s.product_id WHERE s.status = 'pending' AND s.rep_id = ANY({reps})
                UNION ALL
                SELECT 'joint', u.full_name, coalesce(d.full_name, ph.name, ''), '/joint-visits', j.created_at
                FROM joint_visit j JOIN app_user u ON u.id = j.requested_by
                LEFT JOIN plan_item pi ON pi.id = j.plan_item_id LEFT JOIN visit v ON v.id = j.visit_id
                LEFT JOIN doctor d ON d.id = coalesce(pi.doctor_id, v.doctor_id) LEFT JOIN pharmacy ph ON ph.id = coalesce(pi.pharmacy_id, v.pharmacy_id)
                WHERE j.status = 'requested' AND j.manager_id = {manager}
            ) w ORDER BY at, "Kind" LIMIT {take}
            """).ToListAsync(ct);
}
