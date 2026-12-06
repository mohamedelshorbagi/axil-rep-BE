using AxilRep.Application.Admin;
using AxilRep.Application.Targets;
using AxilRep.Infrastructure.Admin;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AxilRep.Infrastructure.Targets;

/// <summary>Targets and their achievement in PostgreSQL. Achievement is computed in SQL from visits, doctor assignments and delivered orders.</summary>
public sealed class EfTargetStore(AxilDbContext db) : ITargetStore
{
    private sealed class RepRow { public Guid Id { get; set; } public string Name { get; set; } = ""; public bool Active { get; set; } public string Email { get; set; } = ""; }
    private sealed class AreaRow { public Guid RepId { get; set; } public Guid AreaId { get; set; } }
    private sealed class ExistingRow { public Guid RepId { get; set; } public string Metric { get; set; } = ""; public decimal Amount { get; set; } }
    private sealed class LineRow { public Guid RepId { get; set; } public string RepName { get; set; } = ""; public string Metric { get; set; } = ""; public decimal Amount { get; set; } public decimal Achieved { get; set; } }

    private async Task<IReadOnlyList<Guid>> AreasOfAsync(Guid repId, CancellationToken ct) =>
        await db.Database.SqlQuery<Guid>($"""SELECT area_id AS "Value" FROM rep_area WHERE rep_id = {repId} AND ended_at IS NULL ORDER BY area_id""").ToListAsync(ct);

    public async Task<IReadOnlyDictionary<string, TargetRep>> FindRepsByEmailAsync(IReadOnlyList<string> emails, CancellationToken ct = default)
    {
        var lower = emails.Select(e => e.ToLowerInvariant()).ToArray();
        var rows = await db.Database.SqlQuery<RepRow>($"""SELECT id AS "Id", full_name AS "Name", is_active AS "Active", email AS "Email" FROM app_user WHERE lower(email) = ANY({lower})""").ToListAsync(ct);
        var ids = rows.Select(r => r.Id).ToArray();
        var areas = (await db.Database.SqlQuery<AreaRow>($"""SELECT rep_id AS "RepId", area_id AS "AreaId" FROM rep_area WHERE ended_at IS NULL AND rep_id = ANY({ids})""").ToListAsync(ct))
            .GroupBy(a => a.RepId).ToDictionary(g => g.Key, g => (IReadOnlyList<Guid>)g.Select(a => a.AreaId).ToList());
        return rows.ToDictionary(r => r.Email, r => new TargetRep(r.Id, r.Name, r.Active, areas.GetValueOrDefault(r.Id) ?? []), StringComparer.OrdinalIgnoreCase);
    }

    public async Task<TargetRep?> GetRepAsync(Guid id, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQuery<RepRow>($"""SELECT id AS "Id", full_name AS "Name", is_active AS "Active", email AS "Email" FROM app_user WHERE id = {id}""").ToListAsync(ct);
        return rows.Count == 0 ? null : new TargetRep(rows[0].Id, rows[0].Name, rows[0].Active, await AreasOfAsync(id, ct));
    }

    public async Task<IReadOnlyDictionary<(Guid Rep, string Metric), decimal>> ExistingAsync(DateOnly start, DateOnly end, IReadOnlyList<Guid> reps, CancellationToken ct = default)
    {
        var ids = reps.ToArray();
        var rows = await db.Database.SqlQuery<ExistingRow>($"""
            SELECT t.rep_id AS "RepId", t.metric AS "Metric", t.amount AS "Amount" FROM target t JOIN target_period p ON p.id = t.period_id
            WHERE p.period_start = {start} AND p.period_end = {end} AND t.rep_id = ANY({ids})
            """).ToListAsync(ct);
        return rows.ToDictionary(r => (r.RepId, r.Metric), r => r.Amount);
    }

    public async Task<int> UpsertAsync(DateOnly start, DateOnly end, IReadOnlyList<NewTarget> targets, Guid by, AuditRecord audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlAsync($"INSERT INTO target_period (period_start, period_end) VALUES ({start}, {end}) ON CONFLICT (period_start, period_end) DO NOTHING", ct);
        var period = await db.Database.SqlQuery<Guid>($"""SELECT id AS "Value" FROM target_period WHERE period_start = {start} AND period_end = {end}""").SingleAsync(ct);
        foreach (var t in targets)
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO target (period_id, rep_id, metric, amount, set_by) VALUES ({period}, {t.RepId}, {t.Metric}, {t.Amount}, {by})
                ON CONFLICT (period_id, rep_id, metric) DO UPDATE SET amount = EXCLUDED.amount, set_by = EXCLUDED.set_by
                """, ct);
        db.AuditLog.Add(EfAdminStore.ToRow(audit));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return targets.Count;
    }

    public async Task<IReadOnlyList<TargetLine>> ReportAsync(DateOnly start, DateOnly end, TargetFilter f, Guid? repId, CancellationToken ct = default)
    {
        var next = end.AddDays(1);
        var allAreas = f.Areas is null; var areas = (f.Areas ?? []).ToArray();
        var hasOnly = f.OnlyRep is not null; var only = f.OnlyRep ?? Guid.Empty;
        var hasRep = repId is not null; var rep = repId ?? Guid.Empty;
        var rows = await db.Database.SqlQuery<LineRow>($"""
            SELECT t.rep_id AS "RepId", u.full_name AS "RepName", t.metric AS "Metric", t.amount AS "Amount",
              (CASE t.metric
                 WHEN 'visits' THEN (SELECT count(*) FROM visit v WHERE v.rep_id = t.rep_id AND v.status = 'completed' AND v.completed_at >= {start}::timestamptz AND v.completed_at < {next}::timestamptz)::numeric
                 WHEN 'coverage' THEN (
                    SELECT CASE WHEN total = 0 THEN 0 ELSE round(100.0 * visited / total, 2) END FROM (
                      SELECT (SELECT count(*) FROM doctor_assignment a JOIN doctor d ON d.id = a.doctor_id WHERE a.rep_id = t.rep_id AND a.ended_at IS NULL AND d.active) AS total,
                             (SELECT count(DISTINCT v.doctor_id) FROM visit v JOIN doctor_assignment a ON a.doctor_id = v.doctor_id AND a.rep_id = t.rep_id AND a.ended_at IS NULL
                              WHERE v.rep_id = t.rep_id AND v.status = 'completed' AND v.completed_at >= {start}::timestamptz AND v.completed_at < {next}::timestamptz) AS visited) c)
                 ELSE COALESCE((SELECT sum(o.net_total) FROM customer_order o
                                WHERE o.status = 'delivered'
                                  AND o.pharmacy_id IN (SELECT dp.pharmacy_id FROM doctor_assignment a JOIN doctor_pharmacy dp ON dp.doctor_id = a.doctor_id WHERE a.rep_id = t.rep_id AND a.ended_at IS NULL)
                                  AND EXISTS (SELECT 1 FROM order_status_history h WHERE h.order_id = o.id AND h.to_status = 'delivered' AND h.created_at >= {start}::timestamptz AND h.created_at < {next}::timestamptz)), 0)
               END) AS "Achieved"
            FROM target t JOIN target_period p ON p.id = t.period_id JOIN app_user u ON u.id = t.rep_id
            WHERE p.period_start = {start} AND p.period_end = {end}
              AND (CASE WHEN {hasOnly} THEN t.rep_id = {only}
                        ELSE ({allAreas} OR EXISTS (SELECT 1 FROM rep_area ra WHERE ra.rep_id = t.rep_id AND ra.ended_at IS NULL AND ra.area_id = ANY({areas}))) END)
              AND (NOT {hasRep} OR t.rep_id = {rep})
            ORDER BY u.full_name, t.rep_id, t.metric
            """).ToListAsync(ct);
        return rows.Select(r => new TargetLine(r.RepId, r.RepName, r.Metric, r.Amount, r.Achieved, TargetService.Percent(r.Achieved, r.Amount))).ToList();
    }
}
