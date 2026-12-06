using AxilRep.Application.Inventory;
using AxilRep.Application.Orders;
using AxilRep.Infrastructure.Inventory;
using AxilRep.Infrastructure.Persistence;
using AxilRep.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Tests;

/// <summary>Real PostgreSQL tests (AXILR_TEST_DB): batches, the movement log, holds that never oversell, earliest-expiry-first issuing.</summary>
public class EfInventoryStoreTests
{
    private static string Conn => Environment.GetEnvironmentVariable(PgFactAttribute.EnvVar)!;
    private static readonly TestClock Clock = new(DateTimeOffset.UtcNow);
    private static AxilDbContext NewDb() => new(new DbContextOptionsBuilder<AxilDbContext>().UseNpgsql(Conn).Options);
    private static EfInventoryStore Store(AxilDbContext db) => new(db, Clock);
    private static string Tag() => Guid.NewGuid().ToString("N")[..8];
    private static DateOnly In(int days) => DateOnly.FromDateTime(DateTime.UtcNow).AddDays(days);

    private static async Task ExecAsync(string sql)
    {
        await using var c = new NpgsqlConnection(Conn);
        await c.OpenAsync();
        await new NpgsqlCommand(sql, c).ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(string sql)
    {
        await using var c = new NpgsqlConnection(Conn);
        await c.OpenAsync();
        return (T)Convert.ChangeType((await new NpgsqlCommand(sql, c).ExecuteScalarAsync())!, typeof(T));
    }

    private static async Task<Guid> ProductAsync()
    {
        var line = Guid.NewGuid(); var id = Guid.NewGuid();
        await ExecAsync($"INSERT INTO product_line (id, code, name_en, name_ar) VALUES ('{line}', 'L{Tag()}', 'Line', 'خط'); " +
                        $"INSERT INTO product (id, code, line_id, name_en, name_ar, pharmacy_price, public_price) VALUES ('{id}', 'P{Tag()}', '{line}', 'Panadol', 'بانادول', 100, 120)");
        return id;
    }

    private static async Task<Guid> OrderAsync(Guid product, int qty, string status = "requested")
    {
        var uid = Guid.NewGuid(); var pid = Guid.NewGuid(); var id = Guid.NewGuid();
        await ExecAsync($"INSERT INTO app_user (id, full_name, email) VALUES ('{uid}', 'Pharm', '{uid:N}@t.com'); " +
                        $"INSERT INTO pharmacy (id, system_code, name, app_user_id, app_registered) VALUES ('{pid}', 'T{Tag()}', 'Al Amal', '{uid}', true); " +
                        $"INSERT INTO customer_order (id, pharmacy_id, status, payment_method) VALUES ('{id}', '{pid}', '{status}', 'cash'); " +
                        $"INSERT INTO order_line (order_id, product_id, qty_requested, unit_price, unit_net_price) VALUES ('{id}', '{product}', {qty}, 100, 100)");
        return id;
    }

    [PgFact]
    public async Task Receiving_makes_a_batch_logs_it_and_a_second_delivery_adds_to_the_same_batch()
    {
        var p = await ProductAsync();
        await using var db = NewDb(); var s = Store(db);
        var a = await s.ReceiveAsync(p, "B1", In(100), 40, null, "first delivery");
        Assert.Equal(ReceiveOutcome.Ok, a.Outcome);
        var b = await s.ReceiveAsync(p, "B1", In(100), 10, null, null);
        Assert.Equal(a.BatchId, b.BatchId);
        Assert.Equal(50, (await s.GetBatchAsync(a.BatchId!.Value))!.Units);
        Assert.Equal(ReceiveOutcome.ExpiryMismatch, (await s.ReceiveAsync(p, "B1", In(200), 5, null, null)).Outcome);
        Assert.Equal(ReceiveOutcome.ProductNotFound, (await s.ReceiveAsync(Guid.NewGuid(), "B1", In(100), 5, null, null)).Outcome);
        var level = (await s.GetLevelAsync(p))!;
        Assert.Equal((50, 0, 50), (level.OnHand, level.Reserved, level.Available));
        var moves = await s.ListMovementsAsync(p, null, 0, 10);
        Assert.Equal(2, moves.Total);
        Assert.Equal("receipt", moves.Items[0].Type);
    }

    [PgFact]
    public async Task Holds_are_clamped_to_the_free_units_and_shown_as_reserved()
    {
        var p = await ProductAsync();
        await using var db = NewDb(); var s = Store(db);
        await s.ReceiveAsync(p, "B1", In(100), 10, null, null);
        var o1 = await OrderAsync(p, 7); var o2 = await OrderAsync(p, 7);
        Assert.Equal(7, (await s.ReserveAsync(o1, [new ReservationLine(p, 7)])).Single().Qty);
        Assert.Equal(3, (await s.ReserveAsync(o2, [new ReservationLine(p, 7)])).Single().Qty);   // only 3 were free
        Assert.Equal(0, (await s.GetAvailableAsync([p]))[p]);
        // repeating the same call for the same order changes nothing
        Assert.Equal(3, (await s.ReserveAsync(o2, [new ReservationLine(p, 7)])).Single().Qty);
        var level = (await s.GetLevelAsync(p))!;
        Assert.Equal((10, 10, 0), (level.OnHand, level.Reserved, level.Available));
        await s.ResizeAsync(o1, [new ReservationLine(p, 2)]);
        Assert.Equal(5, (await s.GetAvailableAsync([p]))[p]);
        await s.ReleaseAsync(o2);
        Assert.Equal(8, (await s.GetAvailableAsync([p]))[p]);
    }

    [PgFact]
    public async Task Twenty_orders_racing_for_ten_units_never_hold_more_than_ten()
    {
        var p = await ProductAsync();
        await using (var db = NewDb()) await Store(db).ReceiveAsync(p, "B1", In(100), 10, null, null);
        var orders = new List<Guid>();
        for (var i = 0; i < 20; i++) orders.Add(await OrderAsync(p, 1));
        var held = await Task.WhenAll(orders.Select(async id =>
        {
            await using var db = NewDb();
            return (await Store(db).ReserveAsync(id, [new ReservationLine(p, 1)])).Sum(l => l.Qty);
        }));
        Assert.Equal(10, held.Sum());
        Assert.Equal(10, await ScalarAsync<int>($"SELECT coalesce(sum(units),0) FROM stock_reservation WHERE product_id = '{p}' AND status = 'active'"));
        await using var check = NewDb();
        Assert.Equal(0, (await Store(check).GetAvailableAsync([p]))[p]);
    }

    [PgFact]
    public async Task A_write_off_racing_a_hold_never_leaves_the_hold_uncovered()
    {
        var p = await ProductAsync();
        Guid batch;
        await using (var db = NewDb()) batch = (await Store(db).ReceiveAsync(p, "B1", In(100), 10, null, null)).BatchId!.Value;
        var o = await OrderAsync(p, 8);
        var tasks = new List<Task>
        {
            Task.Run(async () => { await using var db = NewDb(); await Store(db).ReserveAsync(o, [new ReservationLine(p, 8)]); }),
            Task.Run(async () => { await using var db = NewDb(); await Store(db).WriteOffAsync(batch, 5, null, "damaged"); })
        };
        await Task.WhenAll(tasks);
        var onHand = await ScalarAsync<int>($"SELECT units FROM stock_batch WHERE id = '{batch}'");
        var held = await ScalarAsync<int>($"SELECT coalesce(sum(units),0) FROM stock_reservation WHERE product_id = '{p}' AND status = 'active'");
        Assert.True(held <= onHand, $"held {held} but only {onHand} on hand");
    }

    [PgFact]
    public async Task Write_off_refuses_more_than_the_batch_or_than_the_free_units()
    {
        var p = await ProductAsync();
        await using var db = NewDb(); var s = Store(db);
        var batch = (await s.ReceiveAsync(p, "B1", In(100), 10, null, null)).BatchId!.Value;
        Assert.Equal(MoveOutcome.WouldGoNegative, await s.WriteOffAsync(batch, 11, null, "x"));
        await s.ReserveAsync(await OrderAsync(p, 8), [new ReservationLine(p, 8)]);
        Assert.Equal(MoveOutcome.NotEnoughFree, await s.WriteOffAsync(batch, 3, null, "x"));
        Assert.Equal(MoveOutcome.Ok, await s.WriteOffAsync(batch, 2, null, "expired"));
        Assert.Equal(MoveOutcome.NotFound, await s.WriteOffAsync(Guid.NewGuid(), 1, null, "x"));
        Assert.Equal(8, (await s.GetBatchAsync(batch))!.Units);
    }

    [PgFact]
    public async Task A_count_logs_the_difference_and_nothing_when_it_did_not_change()
    {
        var p = await ProductAsync();
        await using var db = NewDb(); var s = Store(db);
        var batch = (await s.ReceiveAsync(p, "B1", In(100), 10, null, null)).BatchId!.Value;
        Assert.Equal(MoveOutcome.Ok, await s.CountAsync(batch, 10, null, "recount"));
        Assert.Equal(1, (await s.ListMovementsAsync(p, null, 0, 10)).Total);
        Assert.Equal(MoveOutcome.Ok, await s.CountAsync(batch, 7, null, "three missing"));
        Assert.Equal(7, (await s.GetBatchAsync(batch))!.Units);
        var last = (await s.ListMovementsAsync(null, batch, 0, 10)).Items[0];
        Assert.Equal(("adjustment", -3), (last.Type, last.Units));
    }

    [PgFact]
    public async Task Issuing_takes_earliest_expiry_first_skips_expired_batches_and_reports_a_shortfall()
    {
        var p = await ProductAsync();
        await using var db = NewDb(); var s = Store(db);
        var old = (await s.ReceiveAsync(p, "OLD", In(-1), 3, null, null)).BatchId;   // received, then expired
        var late = (await s.ReceiveAsync(p, "LATE", In(300), 5, null, null)).BatchId!.Value;
        var soon = (await s.ReceiveAsync(p, "SOON", In(30), 4, null, null)).BatchId!.Value;
        var order = await OrderAsync(p, 6);
        await s.ReserveAsync(order, [new ReservationLine(p, 6)]);
        var r = await s.IssueAsync(order, null);
        Assert.Equal(6, r.Issued.Single().Qty);
        Assert.Empty(r.Short);
        Assert.Equal(0, (await s.GetBatchAsync(soon))!.Units);
        Assert.Equal(3, (await s.GetBatchAsync(late))!.Units);
        Assert.Equal(3, (await s.GetBatchAsync(old!.Value))!.Units);   // expired stock is never issued
        Assert.Equal("fulfilled", await ScalarAsync<string>($"SELECT status FROM stock_reservation WHERE order_id = '{order}'"));

        // an order holding more than the sellable stock left gets what exists and the rest is reported
        var big = await OrderAsync(p, 10);
        await s.ReserveAsync(big, [new ReservationLine(p, 3)]);
        await s.ResizeAsync(big, [new ReservationLine(p, 3)]);
        await ExecAsync($"UPDATE stock_reservation SET units = 3 WHERE order_id = '{big}'");
        await s.CountAsync(late, 1, null, "two broken");
        var r2 = await s.IssueAsync(big, null);
        Assert.Equal(1, r2.Issued.Single().Qty);
        Assert.Equal(2, r2.Short.Single().Qty);
        Assert.Equal("active", await ScalarAsync<string>($"SELECT status FROM stock_reservation WHERE order_id = '{big}'"));
    }

    [PgFact]
    public async Task Minimum_levels_flag_low_stock_and_the_list_filters_and_searches()
    {
        var p = await ProductAsync();
        await using var db = NewDb(); var s = Store(db);
        await s.ReceiveAsync(p, "B1", In(100), 10, null, null);
        Assert.True(await s.SetMinLevelAsync(p, 12, null));
        Assert.False(await s.SetMinLevelAsync(Guid.NewGuid(), 1, null));
        var level = (await s.GetLevelAsync(p))!;
        Assert.True(level.Low);
        var code = await ScalarAsync<string>($"SELECT code FROM product WHERE id = '{p}'");
        var found = await s.ListLevelsAsync(code, true, 0, 10);
        Assert.Equal(p, found.Items.Single().ProductId);
        await s.SetMinLevelAsync(p, 5, null);
        Assert.Empty((await s.ListLevelsAsync(code, true, 0, 10)).Items);
        Assert.Single((await s.ListLevelsAsync(code, false, 0, 10)).Items);
    }

    [PgFact]
    public async Task Preorders_with_the_product_are_listed_oldest_first_and_only_while_still_preorders()
    {
        var p = await ProductAsync();
        await using var db = NewDb(); var s = Store(db);
        var first = await OrderAsync(p, 2, "preorder");
        await Task.Delay(20);
        var second = await OrderAsync(p, 2, "preorder");
        await OrderAsync(p, 2, "requested");
        Assert.Equal([first, second], await s.ListPreordersWithProductAsync(p));
    }

    [PgFact]
    public async Task Receiving_stock_releases_a_waiting_preorder_end_to_end()
    {
        var p = await ProductAsync();
        var pre = await OrderAsync(p, 4, "preorder");
        await using var db = NewDb();
        var store = Store(db);
        var orders = new AxilRep.Infrastructure.Orders.EfOrderStore(db);
        var svc = new InventoryService(store, orders, new RecordingEvents(), new NoopAudit());
        var user = Guid.NewGuid();
        await ExecAsync($"INSERT INTO app_user (id, full_name, email) VALUES ('{user}', 'Keeper', '{user:N}@t.com')");
        var r = await svc.ReceiveAsync(new ReceiveStockRequest(p, "B1", In(100), 10, null), user);
        Assert.True(r.Succeeded);
        Assert.Equal("requested", await ScalarAsync<string>($"SELECT status FROM customer_order WHERE id = '{pre}'"));
        Assert.Equal(4, await ScalarAsync<int>($"SELECT units FROM stock_reservation WHERE order_id = '{pre}' AND status = 'active'"));
        Assert.Equal(6, (await store.GetAvailableAsync([p]))[p]);
    }

    private sealed class NoopAudit : AxilRep.Application.Admin.IAuditWriter
    {
        public Task WriteAsync(AxilRep.Application.Admin.AuditRecord record, CancellationToken ct = default) => Task.CompletedTask;
    }
}
