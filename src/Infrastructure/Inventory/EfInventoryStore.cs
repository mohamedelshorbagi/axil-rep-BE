using AxilRep.Application.Inventory;
using AxilRep.Application.Orders;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Infrastructure.Inventory;

/// <summary>
/// Stock in PostgreSQL. Every change is one transaction and takes a per-product advisory lock first (the same lock the database triggers take),
/// so two orders reserving the same product, or a write-off racing a reservation, always take turns and nothing is oversold.
/// </summary>
public sealed class EfInventoryStore(AxilDbContext db, TimeProvider clock) : IInventoryStore
{
    private DateOnly Today => DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);

    private sealed class LevelRow
    {
        public Guid ProductId { get; set; }
        public string Code { get; set; } = "";
        public string NameEn { get; set; } = "";
        public string NameAr { get; set; } = "";
        public long OnHand { get; set; }
        public long Reserved { get; set; }
        public long Available { get; set; }
        public int? MinUnits { get; set; }
    }

    private sealed class BatchRow
    {
        public Guid Id { get; set; }
        public Guid ProductId { get; set; }
        public string BatchNo { get; set; } = "";
        public DateOnly ExpiryDate { get; set; }
        public int Units { get; set; }
    }

    private sealed class MovementRow
    {
        public long Id { get; set; }
        public Guid BatchId { get; set; }
        public string BatchNo { get; set; } = "";
        public Guid ProductId { get; set; }
        public string Type { get; set; } = "";
        public int Units { get; set; }
        public string? RefType { get; set; }
        public Guid? RefId { get; set; }
        public Guid? UserId { get; set; }
        public string? Note { get; set; }
        public DateTimeOffset At { get; set; }
    }

    private sealed class ReservationRow
    {
        public Guid Id { get; set; }
        public Guid ProductId { get; set; }
        public int Units { get; set; }
    }

    private static StockLevel ToLevel(LevelRow r) =>
        new(r.ProductId, r.Code, r.NameEn, r.NameAr, r.OnHand, r.Reserved, r.Available, r.MinUnits, r.MinUnits is { } m && r.Available <= m);

    private static string Like(string? s) => s is null ? "" : "%" + s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";

    public async Task<StockLevelPage> ListLevelsAsync(string? search, bool lowOnly, int skip, int take, CancellationToken ct = default)
    {
        var like = Like(search);
        var hasSearch = search is not null;
        var total = await db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM product p JOIN product_stock s ON s.product_id = p.id
            WHERE p.active AND (NOT {hasSearch} OR p.code ILIKE {like} OR p.name_en ILIKE {like} OR p.name_ar ILIKE {like})
              AND (NOT {lowOnly} OR (s.min_units IS NOT NULL AND s.available <= s.min_units))
            """).SingleAsync(ct);
        var rows = await db.Database.SqlQuery<LevelRow>($"""
            SELECT p.id AS "ProductId", p.code AS "Code", p.name_en AS "NameEn", p.name_ar AS "NameAr",
                   s.on_hand AS "OnHand", s.reserved AS "Reserved", s.available AS "Available", s.min_units AS "MinUnits"
            FROM product p JOIN product_stock s ON s.product_id = p.id
            WHERE p.active AND (NOT {hasSearch} OR p.code ILIKE {like} OR p.name_en ILIKE {like} OR p.name_ar ILIKE {like})
              AND (NOT {lowOnly} OR (s.min_units IS NOT NULL AND s.available <= s.min_units))
            ORDER BY p.code OFFSET {skip} LIMIT {take}
            """).ToListAsync(ct);
        return new StockLevelPage(rows.Select(ToLevel).ToList(), total);
    }

    public async Task<StockLevel?> GetLevelAsync(Guid productId, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQuery<LevelRow>($"""
            SELECT p.id AS "ProductId", p.code AS "Code", p.name_en AS "NameEn", p.name_ar AS "NameAr",
                   s.on_hand AS "OnHand", s.reserved AS "Reserved", s.available AS "Available", s.min_units AS "MinUnits"
            FROM product p JOIN product_stock s ON s.product_id = p.id WHERE p.id = {productId}
            """).ToListAsync(ct);
        return rows.Count == 0 ? null : ToLevel(rows[0]);
    }

    private StockBatchView ToBatch(BatchRow r) => new(r.Id, r.ProductId, r.BatchNo, r.ExpiryDate, r.Units, r.ExpiryDate < Today);

    public async Task<IReadOnlyList<StockBatchView>> ListBatchesAsync(Guid productId, bool includeEmpty, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQuery<BatchRow>($"""
            SELECT id AS "Id", product_id AS "ProductId", batch_no AS "BatchNo", expiry_date AS "ExpiryDate", units AS "Units"
            FROM stock_batch WHERE product_id = {productId} AND ({includeEmpty} OR units > 0) ORDER BY expiry_date, batch_no
            """).ToListAsync(ct);
        return rows.Select(ToBatch).ToList();
    }

    public async Task<StockBatchView?> GetBatchAsync(Guid batchId, CancellationToken ct = default)
    {
        var rows = await db.Database.SqlQuery<BatchRow>($"""
            SELECT id AS "Id", product_id AS "ProductId", batch_no AS "BatchNo", expiry_date AS "ExpiryDate", units AS "Units" FROM stock_batch WHERE id = {batchId}
            """).ToListAsync(ct);
        return rows.Count == 0 ? null : ToBatch(rows[0]);
    }

    public async Task<StockMovementPage> ListMovementsAsync(Guid? productId, Guid? batchId, int skip, int take, CancellationToken ct = default)
    {
        var hasProduct = productId is not null; var hasBatch = batchId is not null;
        var pid = productId ?? Guid.Empty; var bid = batchId ?? Guid.Empty;
        var total = await db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM stock_movement m JOIN stock_batch b ON b.id = m.batch_id
            WHERE (NOT {hasProduct} OR b.product_id = {pid}) AND (NOT {hasBatch} OR m.batch_id = {bid})
            """).SingleAsync(ct);
        var rows = await db.Database.SqlQuery<MovementRow>($"""
            SELECT m.id AS "Id", m.batch_id AS "BatchId", b.batch_no AS "BatchNo", b.product_id AS "ProductId", m.type AS "Type", m.units AS "Units",
                   m.ref_type AS "RefType", m.ref_id AS "RefId", m.user_id AS "UserId", m.note AS "Note", m.created_at AS "At"
            FROM stock_movement m JOIN stock_batch b ON b.id = m.batch_id
            WHERE (NOT {hasProduct} OR b.product_id = {pid}) AND (NOT {hasBatch} OR m.batch_id = {bid})
            ORDER BY m.id DESC OFFSET {skip} LIMIT {take}
            """).ToListAsync(ct);
        return new StockMovementPage(rows.Select(r => new StockMovementView(r.Id, r.BatchId, r.BatchNo, r.ProductId, r.Type, r.Units, r.RefType, r.RefId, r.UserId, r.Note, r.At)).ToList(), total);
    }

    /// <summary>Per-product lock for the rest of the transaction. The database triggers take the same one, so it is safe to hold twice.</summary>
    private Task LockProductAsync(Guid productId, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({productId.ToString()}, 0))", ct);

    private static bool IsViolation(DbUpdateException e, string state) => e.InnerException is PostgresException p && p.SqlState == state;

    public async Task<ReceiveResult> ReceiveAsync(Guid productId, string batchNo, DateOnly expiry, int units, Guid? userId, string? note, CancellationToken ct = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var exists = await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM product WHERE id = {productId}""").SingleAsync(ct);
            if (exists == 0) return new ReceiveResult(ReceiveOutcome.ProductNotFound, null);
            await LockProductAsync(productId, ct);
            var found = await db.Database.SqlQuery<BatchRow>($"""
                SELECT id AS "Id", product_id AS "ProductId", batch_no AS "BatchNo", expiry_date AS "ExpiryDate", units AS "Units"
                FROM stock_batch WHERE product_id = {productId} AND batch_no = {batchNo}
                """).ToListAsync(ct);
            Guid batchId;
            if (found.Count > 0)
            {
                if (found[0].ExpiryDate != expiry) return new ReceiveResult(ReceiveOutcome.ExpiryMismatch, null);
                batchId = found[0].Id;
            }
            else
            {
                batchId = Guid.NewGuid();
                try { await db.Database.ExecuteSqlAsync($"INSERT INTO stock_batch (id, product_id, batch_no, expiry_date) VALUES ({batchId}, {productId}, {batchNo}, {expiry})", ct); }
                catch (DbUpdateException e) when (IsViolation(e, PostgresErrorCodes.UniqueViolation) && attempt == 0) { continue; }
                catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation && attempt == 0) { continue; }
            }
            await db.Database.ExecuteSqlAsync($"INSERT INTO stock_movement (batch_id, type, units, user_id, note) VALUES ({batchId}, {MovementType.Receipt}, {units}, {userId}, {note})", ct);
            await tx.CommitAsync(ct);
            return new ReceiveResult(ReceiveOutcome.Ok, batchId);
        }
    }

    private async Task<(Guid ProductId, int Units)?> LockBatchAsync(Guid batchId, CancellationToken ct)
    {
        var product = await db.Database.SqlQuery<Guid>($"""SELECT product_id AS "Value" FROM stock_batch WHERE id = {batchId}""").ToListAsync(ct);
        if (product.Count == 0) return null;
        await LockProductAsync(product[0], ct);
        var units = await db.Database.SqlQuery<int>($"""SELECT units AS "Value" FROM stock_batch WHERE id = {batchId} FOR UPDATE""").ToListAsync(ct);
        return units.Count == 0 ? null : (product[0], units[0]);
    }

    public async Task<MoveOutcome> WriteOffAsync(Guid batchId, int units, Guid? userId, string? note, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (await LockBatchAsync(batchId, ct) is not { } b) return MoveOutcome.NotFound;
        if (units > b.Units) return MoveOutcome.WouldGoNegative;
        var free = await db.Database.SqlQuery<long>($"""SELECT available AS "Value" FROM product_stock WHERE product_id = {b.ProductId}""").SingleAsync(ct);
        if (units > free) return MoveOutcome.NotEnoughFree;
        await db.Database.ExecuteSqlAsync($"INSERT INTO stock_movement (batch_id, type, units, user_id, note) VALUES ({batchId}, {MovementType.WriteOff}, {-units}, {userId}, {note})", ct);
        await tx.CommitAsync(ct);
        return MoveOutcome.Ok;
    }

    public async Task<MoveOutcome> CountAsync(Guid batchId, int newUnits, Guid? userId, string? note, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (await LockBatchAsync(batchId, ct) is not { } b) return MoveOutcome.NotFound;
        var delta = newUnits - b.Units;
        if (delta == 0) return MoveOutcome.Ok;
        await db.Database.ExecuteSqlAsync($"INSERT INTO stock_movement (batch_id, type, units, user_id, note) VALUES ({batchId}, {MovementType.Adjustment}, {delta}, {userId}, {note})", ct);
        await tx.CommitAsync(ct);
        return MoveOutcome.Ok;
    }

    public async Task<MoveOutcome> ReturnInAsync(Guid batchId, int units, Guid? userId, string refType, Guid refId, string? note, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (await LockBatchAsync(batchId, ct) is null) return MoveOutcome.NotFound;
        await db.Database.ExecuteSqlAsync($"INSERT INTO stock_movement (batch_id, type, units, ref_type, ref_id, user_id, note) VALUES ({batchId}, {MovementType.ReturnIn}, {units}, {refType}, {refId}, {userId}, {note})", ct);
        await tx.CommitAsync(ct);
        return MoveOutcome.Ok;
    }

    public async Task<bool> SetMinLevelAsync(Guid productId, int minUnits, Guid? userId, CancellationToken ct = default)
    {
        var exists = await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM product WHERE id = {productId}""").SingleAsync(ct);
        if (exists == 0) return false;
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO stock_min_level (product_id, min_units, updated_by) VALUES ({productId}, {minUnits}, {userId})
            ON CONFLICT (product_id) DO UPDATE SET min_units = EXCLUDED.min_units, updated_by = EXCLUDED.updated_by
            """, ct);
        return true;
    }

    public async Task<IReadOnlyDictionary<Guid, int>> GetAvailableAsync(IReadOnlyCollection<Guid> productIds, CancellationToken ct = default)
    {
        var ids = productIds.Distinct().ToArray();
        if (ids.Length == 0) return new Dictionary<Guid, int>();
        var rows = await db.Database.SqlQuery<LevelRow>($"""
            SELECT p.id AS "ProductId", '' AS "Code", '' AS "NameEn", '' AS "NameAr", s.on_hand AS "OnHand", s.reserved AS "Reserved", s.available AS "Available", s.min_units AS "MinUnits"
            FROM product p JOIN product_stock s ON s.product_id = p.id WHERE p.id = ANY({ids})
            """).ToListAsync(ct);
        return rows.ToDictionary(r => r.ProductId, r => (int)Math.Clamp(r.Available, 0, int.MaxValue));
    }

    public async Task<IReadOnlyList<ReservationLine>> ReserveAsync(Guid orderId, IReadOnlyList<ReservationLine> lines, CancellationToken ct = default)
    {
        var wanted = lines.Where(l => l.Qty > 0).GroupBy(l => l.ProductId).Select(g => new ReservationLine(g.Key, g.Sum(l => l.Qty))).OrderBy(l => l.ProductId).ToList();
        var held = new List<ReservationLine>();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        foreach (var line in wanted)
        {
            // products are locked one at a time in a fixed order, so two orders with the same products cannot deadlock
            await LockProductAsync(line.ProductId, ct);
            var onHand = await db.Database.SqlQuery<long>($"""SELECT coalesce(sum(units), 0)::bigint AS "Value" FROM stock_batch WHERE product_id = {line.ProductId}""").SingleAsync(ct);
            var others = await db.Database.SqlQuery<long>($"""
                SELECT coalesce(sum(units), 0)::bigint AS "Value" FROM stock_reservation WHERE product_id = {line.ProductId} AND status = 'active' AND order_id <> {orderId}
                """).SingleAsync(ct);
            var take = (int)Math.Min(line.Qty, Math.Max(onHand - others, 0));
            if (take > 0)
            {
                // update first: the guard trigger runs before ON CONFLICT would resolve, and would count the existing hold twice
                var changed = await db.Database.ExecuteSqlAsync($"UPDATE stock_reservation SET units = {take} WHERE order_id = {orderId} AND product_id = {line.ProductId} AND status = 'active'", ct);
                if (changed == 0)
                    await db.Database.ExecuteSqlAsync($"INSERT INTO stock_reservation (order_id, product_id, units) VALUES ({orderId}, {line.ProductId}, {take})", ct);
                held.Add(new ReservationLine(line.ProductId, take));
            }
            else
            {
                await db.Database.ExecuteSqlAsync($"UPDATE stock_reservation SET status = 'released', closed_at = now() WHERE order_id = {orderId} AND product_id = {line.ProductId} AND status = 'active'", ct);
            }
        }
        await tx.CommitAsync(ct);
        return held;
    }

    public async Task ResizeAsync(Guid orderId, IReadOnlyList<ReservationLine> lines, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var active = await db.Database.SqlQuery<ReservationRow>($"""SELECT id AS "Id", product_id AS "ProductId", units AS "Units" FROM stock_reservation WHERE order_id = {orderId} AND status = 'active' ORDER BY product_id""").ToListAsync(ct);
        foreach (var r in active)
        {
            var now = Math.Min(lines.Where(l => l.ProductId == r.ProductId).Sum(l => l.Qty), r.Units);
            if (now <= 0) await db.Database.ExecuteSqlAsync($"UPDATE stock_reservation SET status = 'released', closed_at = now() WHERE id = {r.Id}", ct);
            else if (now < r.Units) await db.Database.ExecuteSqlAsync($"UPDATE stock_reservation SET units = {now} WHERE id = {r.Id}", ct);
        }
        await tx.CommitAsync(ct);
    }

    public async Task ReleaseAsync(Guid orderId, CancellationToken ct = default) =>
        await db.Database.ExecuteSqlAsync($"UPDATE stock_reservation SET status = 'released', closed_at = now() WHERE order_id = {orderId} AND status = 'active'", ct);

    public async Task<IssueResult> IssueAsync(Guid orderId, Guid? userId, CancellationToken ct = default)
    {
        var issued = new List<ReservationLine>(); var shortfall = new List<ReservationLine>();
        var today = Today;
        // joins the caller's transaction when there is one (dispatch takes the stock out in the same step as the status change)
        await using var own = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        var active = await db.Database.SqlQuery<ReservationRow>($"""SELECT id AS "Id", product_id AS "ProductId", units AS "Units" FROM stock_reservation WHERE order_id = {orderId} AND status = 'active' ORDER BY product_id""").ToListAsync(ct);
        foreach (var r in active)
        {
            await LockProductAsync(r.ProductId, ct);
            var batches = await db.Database.SqlQuery<BatchRow>($"""
                SELECT id AS "Id", product_id AS "ProductId", batch_no AS "BatchNo", expiry_date AS "ExpiryDate", units AS "Units"
                FROM stock_batch WHERE product_id = {r.ProductId} AND units > 0 AND expiry_date >= {today} ORDER BY expiry_date, batch_no FOR UPDATE
                """).ToListAsync(ct);
            var left = r.Units;
            foreach (var b in batches)
            {
                if (left == 0) break;
                var take = Math.Min(left, b.Units);
                await db.Database.ExecuteSqlAsync($"INSERT INTO stock_movement (batch_id, type, units, ref_type, ref_id, user_id) VALUES ({b.Id}, {MovementType.Issue}, {-take}, 'order', {orderId}, {userId})", ct);
                left -= take;
            }
            var done = r.Units - left;
            if (done > 0) issued.Add(new ReservationLine(r.ProductId, done));
            if (left == 0) await db.Database.ExecuteSqlAsync($"UPDATE stock_reservation SET status = 'fulfilled', closed_at = now() WHERE id = {r.Id}", ct);
            else
            {
                shortfall.Add(new ReservationLine(r.ProductId, left));
                if (done > 0) await db.Database.ExecuteSqlAsync($"UPDATE stock_reservation SET units = {left} WHERE id = {r.Id}", ct);
            }
        }
        if (own is not null) await own.CommitAsync(ct);
        return new IssueResult(issued, shortfall);
    }

    public async Task<IReadOnlyList<Guid>> ListPreordersWithProductAsync(Guid productId, CancellationToken ct = default) =>
        await db.Database.SqlQuery<Guid>($"""
            SELECT o.id AS "Value" FROM customer_order o JOIN order_line l ON l.order_id = o.id
            WHERE o.status = 'preorder' AND l.product_id = {productId} GROUP BY o.id ORDER BY min(o.created_at), o.id
            """).ToListAsync(ct);
}
