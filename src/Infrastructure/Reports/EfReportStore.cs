using AxilRep.Application.Reports;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AxilRep.Infrastructure.Reports;

public sealed class EfReportStore(AxilDbContext db) : IReportStore
{
    public async Task<IReadOnlyList<SalesRow>> SalesAsync(DateTimeOffset from, DateTimeOffset to, string groupBy, ReportScope s, CancellationToken ct = default)
    {
        var all = s.Areas is null; var areas = s.Areas?.ToArray() ?? [];
        return groupBy switch
        {
            "area" => await db.Database.SqlQuery<SalesRow>($"""
                WITH d AS (SELECT o.id, o.net_total, o.pharmacy_id, (SELECT max(h.created_at) FROM order_status_history h WHERE h.order_id = o.id AND h.to_status = 'delivered') AS at FROM customer_order o WHERE o.status = 'delivered')
                SELECT coalesce(a.code, '-') AS "Key", coalesce(a.name_en, 'No area') AS "Label", count(*)::int AS "Orders",
                       coalesce(sum((SELECT coalesce(sum(coalesce(l.qty_accepted, l.qty_requested)), 0) FROM order_line l WHERE l.order_id = d.id)), 0)::bigint AS "Units", coalesce(sum(d.net_total), 0) AS "Amount"
                FROM d JOIN pharmacy p ON p.id = d.pharmacy_id LEFT JOIN area a ON a.id = p.area_id
                WHERE d.at >= {from} AND d.at < {to} AND ({all} OR p.area_id = ANY({areas})) GROUP BY a.code, a.name_en ORDER BY 5 DESC
                """).ToListAsync(ct),
            "product" => await db.Database.SqlQuery<SalesRow>($"""
                WITH d AS (SELECT o.id, o.pharmacy_id, (SELECT max(h.created_at) FROM order_status_history h WHERE h.order_id = o.id AND h.to_status = 'delivered') AS at FROM customer_order o WHERE o.status = 'delivered')
                SELECT pr.code AS "Key", pr.name_en AS "Label", count(DISTINCT d.id)::int AS "Orders", sum(coalesce(l.qty_accepted, l.qty_requested))::bigint AS "Units",
                       sum(coalesce(l.qty_accepted, l.qty_requested) * l.unit_net_price) AS "Amount"
                FROM d JOIN pharmacy p ON p.id = d.pharmacy_id JOIN order_line l ON l.order_id = d.id JOIN product pr ON pr.id = l.product_id
                WHERE d.at >= {from} AND d.at < {to} AND ({all} OR p.area_id = ANY({areas})) AND coalesce(l.qty_accepted, l.qty_requested) > 0 GROUP BY pr.code, pr.name_en ORDER BY 5 DESC
                """).ToListAsync(ct),
            _ => await db.Database.SqlQuery<SalesRow>($"""
                WITH d AS (SELECT o.id, o.net_total, o.pharmacy_id, (SELECT max(h.created_at) FROM order_status_history h WHERE h.order_id = o.id AND h.to_status = 'delivered') AS at FROM customer_order o WHERE o.status = 'delivered')
                SELECT to_char(d.at AT TIME ZONE 'UTC', 'YYYY-MM') AS "Key", to_char(d.at AT TIME ZONE 'UTC', 'YYYY-MM') AS "Label", count(*)::int AS "Orders",
                       coalesce(sum((SELECT coalesce(sum(coalesce(l.qty_accepted, l.qty_requested)), 0) FROM order_line l WHERE l.order_id = d.id)), 0)::bigint AS "Units", coalesce(sum(d.net_total), 0) AS "Amount"
                FROM d JOIN pharmacy p ON p.id = d.pharmacy_id
                WHERE d.at >= {from} AND d.at < {to} AND ({all} OR p.area_id = ANY({areas})) GROUP BY 1 ORDER BY 1
                """).ToListAsync(ct)
        };
    }

    public async Task<IReadOnlyList<VisitRow>> VisitsAsync(DateTimeOffset from, DateTimeOffset to, ReportScope s, CancellationToken ct = default)
    {
        var all = s.Areas is null; var areas = s.Areas?.ToArray() ?? [];
        return await db.Database.SqlQuery<VisitRow>($"""
            SELECT u.id AS "RepId", u.full_name AS "RepName", count(*)::int AS "Visits", (count(*) FILTER (WHERE v.status = 'completed'))::int AS "Completed",
                   (count(*) FILTER (WHERE NOT v.within_zone))::int AS "OutsideZone", (count(*) FILTER (WHERE v.mock_location))::int AS "Mocked"
            FROM visit v JOIN app_user u ON u.id = v.rep_id
            WHERE v.created_at >= {from} AND v.created_at < {to}
              AND ({all} OR EXISTS (SELECT 1 FROM rep_area ra WHERE ra.rep_id = v.rep_id AND ra.ended_at IS NULL AND ra.area_id = ANY({areas})))
            GROUP BY u.id, u.full_name ORDER BY 3 DESC, 2
            """).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<FlaggedRow>> FlaggedAsync(DateTimeOffset from, DateTimeOffset to, ReportScope s, CancellationToken ct = default)
    {
        var all = s.Areas is null; var areas = s.Areas?.ToArray() ?? [];
        return await db.Database.SqlQuery<FlaggedRow>($"""
            SELECT f.source AS "Source", u.full_name AS "RepName", f.created_at AS "At", f.within_zone AS "WithinZone", f.mock_location AS "Mock", f.distance_m AS "DistanceM", f.reason AS "Reason"
            FROM flagged_checkin f JOIN app_user u ON u.id = f.rep_id
            WHERE f.created_at >= {from} AND f.created_at < {to}
              AND ({all} OR EXISTS (SELECT 1 FROM rep_area ra WHERE ra.rep_id = f.rep_id AND ra.ended_at IS NULL AND ra.area_id = ANY({areas})))
            ORDER BY f.created_at DESC LIMIT 2000
            """).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<NotVisitedRow>> NotVisitedAsync(string type, DateTimeOffset before, ReportScope s, CancellationToken ct = default)
    {
        var all = s.Areas is null; var areas = s.Areas?.ToArray() ?? [];
        return type == "doctor"
            ? await db.Database.SqlQuery<NotVisitedRow>($"""
                SELECT coalesce(d.code, '-') AS "Code", d.full_name AS "Name", a.name_en AS "Area", lv.visited_at AS "LastVisit"
                FROM doctor d LEFT JOIN area a ON a.id = d.area_id LEFT JOIN last_visit lv ON lv.target_id = d.id AND lv.target_type = 'doctor'
                WHERE d.active AND (lv.visited_at IS NULL OR lv.visited_at < {before}) AND ({all} OR d.area_id = ANY({areas})) ORDER BY lv.visited_at NULLS FIRST, d.full_name LIMIT 2000
                """).ToListAsync(ct)
            : await db.Database.SqlQuery<NotVisitedRow>($"""
                SELECT p.system_code AS "Code", p.name AS "Name", a.name_en AS "Area", lv.visited_at AS "LastVisit"
                FROM pharmacy p LEFT JOIN area a ON a.id = p.area_id LEFT JOIN last_visit lv ON lv.target_id = p.id AND lv.target_type = 'pharmacy'
                WHERE p.active AND (lv.visited_at IS NULL OR lv.visited_at < {before}) AND ({all} OR p.area_id = ANY({areas})) ORDER BY lv.visited_at NULLS FIRST, p.name LIMIT 2000
                """).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<StockRow>> StockAsync(DateOnly? expiringBefore, CancellationToken ct = default) =>
        await db.Database.SqlQuery<StockRow>($"""
            SELECT p.code AS "ProductCode", p.name_en AS "ProductName", b.batch_no AS "BatchNo", b.expiry_date AS "Expiry", b.units AS "Units"
            FROM stock_batch b JOIN product p ON p.id = b.product_id
            WHERE b.units > 0 AND ({expiringBefore}::date IS NULL OR b.expiry_date <= {expiringBefore}) ORDER BY b.expiry_date, p.code LIMIT 5000
            """).ToListAsync(ct);
}
