using AxilRep.Application.Admin;
using AxilRep.Application.Fulfilment;
using AxilRep.Application.Inventory;
using AxilRep.Application.Orders;
using AxilRep.Infrastructure.Fulfilment;
using AxilRep.Infrastructure.Inventory;
using AxilRep.Infrastructure.Orders;
using AxilRep.Infrastructure.Persistence;
using AxilRep.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Tests;

/// <summary>Real PostgreSQL tests (AXILR_TEST_DB): dispatch is one atomic step and safe to repeat; sending less splits the rest into a pre-order.</summary>
public class EfFulfilmentTests
{
    private static string Conn => Environment.GetEnvironmentVariable(PgFactAttribute.EnvVar)!;
    private static readonly TestClock Clock = new(DateTimeOffset.UtcNow);
    private static AxilDbContext NewDb() => new(new DbContextOptionsBuilder<AxilDbContext>().UseNpgsql(Conn).Options);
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

    private static async Task<Guid> UserAsync()
    {
        var id = Guid.NewGuid();
        await ExecAsync($"INSERT INTO app_user (id, full_name, email) VALUES ('{id}', 'User', '{id:N}@t.com')");
        return id;
    }

    private static async Task<Guid> ProductAsync()
    {
        var line = Guid.NewGuid(); var id = Guid.NewGuid();
        await ExecAsync($"INSERT INTO product_line (id, code, name_en, name_ar) VALUES ('{line}', 'L{Tag()}', 'Line', 'خط'); " +
                        $"INSERT INTO product (id, code, line_id, name_en, name_ar, pharmacy_price, public_price) VALUES ('{id}', 'P{Tag()}', '{line}', 'Panadol', 'بانادول', 100, 120)");
        return id;
    }

    private static async Task ReceiveAsync(Guid product, string batch, int days, int units)
    {
        await using var db = NewDb();
        await new EfInventoryStore(db, Clock).ReceiveAsync(product, batch, In(days), units, null, null);
    }

    /// <summary>A preparing order with the given (product, qty) lines, price 100 each, and a stock hold for each line.</summary>
    private static async Task<Guid> PreparingOrderAsync(params (Guid Product, int Qty)[] lines)
    {
        var uid = await UserAsync(); var pid = Guid.NewGuid(); var id = Guid.NewGuid();
        var gross = lines.Sum(l => l.Qty * 100);
        await ExecAsync($"INSERT INTO pharmacy (id, system_code, name, app_user_id, app_registered) VALUES ('{pid}', 'T{Tag()}', 'Al Amal', '{uid}', true); " +
                        $"INSERT INTO customer_order (id, pharmacy_id, status, payment_method, gross_total, net_total) VALUES ('{id}', '{pid}', 'requested', 'cash', {gross}, {gross})");
        foreach (var l in lines)
            await ExecAsync($"INSERT INTO order_line (order_id, product_id, qty_requested, unit_price, unit_net_price) VALUES ('{id}', '{l.Product}', {l.Qty}, 100, 100)");
        await using var db = NewDb();
        await new EfInventoryStore(db, Clock).ReserveAsync(id, lines.Select(l => new ReservationLine(l.Product, l.Qty)).ToList());
        await ExecAsync($"UPDATE customer_order SET status = 'accepted' WHERE id = '{id}'; UPDATE customer_order SET status = 'preparing' WHERE id = '{id}'; " +
                        $"UPDATE order_line SET qty_accepted = qty_requested WHERE order_id = '{id}'");
        return id;
    }

    private static EfFulfilmentStore Fulfil(AxilDbContext db) => new(db, new EfInventoryStore(db, Clock));

    [PgFact]
    public async Task Delivery_reps_are_the_active_sales_reps_by_name()
    {
        var t = Tag();
        var on = Guid.NewGuid(); var off = Guid.NewGuid(); var other = Guid.NewGuid();
        await ExecAsync($"""
            INSERT INTO app_user (id, full_name, email, is_active) VALUES
              ('{on}', 'Zed {t}', '{on:N}@t.com', true), ('{off}', 'Amr {t}', '{off:N}@t.com', false), ('{other}', 'Bob {t}', '{other:N}@t.com', true);
            INSERT INTO user_role (user_id, role_id) SELECT u, r.id FROM (VALUES ('{on}'::uuid), ('{off}'::uuid)) v(u), role r WHERE r.code = 'sales_rep';
            INSERT INTO user_role (user_id, role_id) SELECT '{other}', r.id FROM role r WHERE r.code = 'tele_sales';
            """);
        await using var db = NewDb();
        var reps = (await new EfFulfilmentStore(db, new EfInventoryStore(db, Clock)).ListDeliveryRepsAsync()).Where(r => r.FullName.EndsWith(t)).ToList();
        Assert.Equal(on, Assert.Single(reps).Id);
    }

    [PgFact]
    public async Task Dispatch_changes_status_assigns_the_rep_and_takes_stock_earliest_expiry_first()
    {
        var p = await ProductAsync(); var rep = await UserAsync();
        await ReceiveAsync(p, "LATE", 300, 5); await ReceiveAsync(p, "SOON", 30, 4);
        var order = await PreparingOrderAsync((p, 6));
        await using var db = NewDb();
        var r = await Fulfil(db).DispatchAsync(order, rep, rep);
        Assert.Equal(DispatchOutcome.Dispatched, r.Outcome);
        Assert.Equal("ontheway", await ScalarAsync<string>($"SELECT status FROM customer_order WHERE id = '{order}'"));
        Assert.Equal(rep, await ScalarAsync<Guid>($"SELECT assigned_to FROM delivery_assignment WHERE order_id = '{order}'"));
        Assert.Equal(0, await ScalarAsync<int>($"SELECT units FROM stock_batch WHERE product_id = '{p}' AND batch_no = 'SOON'"));
        Assert.Equal(3, await ScalarAsync<int>($"SELECT units FROM stock_batch WHERE product_id = '{p}' AND batch_no = 'LATE'"));
        Assert.Equal("fulfilled", await ScalarAsync<string>($"SELECT status FROM stock_reservation WHERE order_id = '{order}'"));
        Assert.Equal(1, await ScalarAsync<int>($"SELECT count(*) FROM order_status_history WHERE order_id = '{order}' AND to_status = 'ontheway'"));
    }

    [PgFact]
    public async Task Dispatching_again_changes_nothing_and_another_rep_is_refused()
    {
        var p = await ProductAsync(); var rep = await UserAsync(); var other = await UserAsync();
        await ReceiveAsync(p, "B1", 100, 10);
        var order = await PreparingOrderAsync((p, 4));
        await using var db = NewDb();
        Assert.Equal(DispatchOutcome.Dispatched, (await Fulfil(db).DispatchAsync(order, rep, rep)).Outcome);
        Assert.Equal(DispatchOutcome.AlreadyDispatched, (await Fulfil(db).DispatchAsync(order, rep, rep)).Outcome);
        Assert.Equal(DispatchOutcome.WrongRep, (await Fulfil(db).DispatchAsync(order, other, rep)).Outcome);
        Assert.Equal(6, await ScalarAsync<int>($"SELECT units FROM stock_batch WHERE product_id = '{p}'"));
        Assert.Equal(1, await ScalarAsync<int>($"SELECT count(*) FROM stock_movement m JOIN stock_batch b ON b.id = m.batch_id WHERE b.product_id = '{p}' AND m.type = 'issue'"));
    }

    [PgFact]
    public async Task Without_enough_sellable_stock_nothing_changes()
    {
        var p = await ProductAsync(); var rep = await UserAsync();
        await ReceiveAsync(p, "B1", 100, 5);
        var order = await PreparingOrderAsync((p, 5));
        await ExecAsync($"UPDATE stock_batch SET expiry_date = '{In(-2):yyyy-MM-dd}' WHERE product_id = '{p}'");   // the whole batch has expired
        await using var db = NewDb();
        var r = await Fulfil(db).DispatchAsync(order, rep, rep);
        Assert.Equal(DispatchOutcome.NotEnoughStock, r.Outcome);
        Assert.Equal(5, r.Short.Single().Qty);
        Assert.Equal("preparing", await ScalarAsync<string>($"SELECT status FROM customer_order WHERE id = '{order}'"));
        Assert.Equal(0, await ScalarAsync<int>($"SELECT count(*) FROM delivery_assignment WHERE order_id = '{order}'"));
        Assert.Equal(5, await ScalarAsync<int>($"SELECT units FROM stock_batch WHERE product_id = '{p}'"));
        Assert.Equal("active", await ScalarAsync<string>($"SELECT status FROM stock_reservation WHERE order_id = '{order}'"));
    }

    [PgFact]
    public async Task Wrong_status_and_unknown_rep_are_refused()
    {
        var p = await ProductAsync(); var rep = await UserAsync();
        await ReceiveAsync(p, "B1", 100, 5);
        var order = await PreparingOrderAsync((p, 2));
        await using var db = NewDb();
        Assert.Equal(DispatchOutcome.RepNotFound, (await Fulfil(db).DispatchAsync(order, Guid.NewGuid(), rep)).Outcome);
        var accepted = await PreparingOrderAsync((p, 1));
        await ExecAsync($"UPDATE customer_order SET status = 'ontheway' WHERE id = '{accepted}'");   // moved on without an assignment
        Assert.Equal(DispatchOutcome.WrongStatus, (await Fulfil(db).DispatchAsync(accepted, rep, rep)).Outcome);
        Assert.Equal(DispatchOutcome.WrongStatus, (await Fulfil(db).DispatchAsync(Guid.NewGuid(), rep, rep)).Outcome);
    }

    [PgFact]
    public async Task Five_dispatches_at_once_send_the_order_and_take_the_stock_once()
    {
        var p = await ProductAsync(); var rep = await UserAsync();
        await ReceiveAsync(p, "B1", 100, 10);
        var order = await PreparingOrderAsync((p, 6));
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 5).Select(async _ =>
        {
            await using var db = NewDb();
            return (await Fulfil(db).DispatchAsync(order, rep, rep)).Outcome;
        }));
        Assert.Equal(1, outcomes.Count(o => o == DispatchOutcome.Dispatched));
        Assert.Equal(4, outcomes.Count(o => o == DispatchOutcome.AlreadyDispatched));
        Assert.Equal(4, await ScalarAsync<int>($"SELECT units FROM stock_batch WHERE product_id = '{p}'"));
        Assert.Equal(1, await ScalarAsync<int>($"SELECT count(*) FROM delivery_assignment WHERE order_id = '{order}'"));
    }

    private static FulfilmentService Service(AxilDbContext db) =>
        new(new EfOrderStore(db), Fulfil(db), new EfInventoryStore(db, Clock), new RecordingEvents(), new NoopAudit());

    [PgFact]
    public async Task Sending_less_lowers_the_order_and_makes_a_preorder_for_the_rest()
    {
        var a = await ProductAsync(); var b = await ProductAsync(); var user = await UserAsync();
        await ReceiveAsync(a, "B1", 100, 10); await ReceiveAsync(b, "B1", 100, 10);
        var order = await PreparingOrderAsync((a, 10), (b, 4));
        await using var db = NewDb();
        var r = await Service(db).ShortPickAsync(order, new ShortPickRequest([new PickedLine(a, 6)], "only 6 on the shelf"), user);
        Assert.True(r.Succeeded, r.Message);
        Assert.Equal(6, await ScalarAsync<int>($"SELECT qty_accepted FROM order_line WHERE order_id = '{order}' AND product_id = '{a}'"));
        Assert.Equal(4, await ScalarAsync<int>($"SELECT qty_accepted FROM order_line WHERE order_id = '{order}' AND product_id = '{b}'"));
        Assert.Equal(1000m, await ScalarAsync<decimal>($"SELECT net_total FROM customer_order WHERE id = '{order}'"));
        var pre = r.Value!.PreorderId!.Value;
        Assert.Equal("preorder", await ScalarAsync<string>($"SELECT status FROM customer_order WHERE id = '{pre}'"));
        Assert.Equal(order, await ScalarAsync<Guid>($"SELECT parent_order_id FROM customer_order WHERE id = '{pre}'"));
        Assert.Equal(4, await ScalarAsync<int>($"SELECT qty_requested FROM order_line WHERE order_id = '{pre}' AND product_id = '{a}'"));
        Assert.Equal(400m, await ScalarAsync<decimal>($"SELECT net_total FROM customer_order WHERE id = '{pre}'"));
        // the hold shrinks to what is sent, freeing the 4 for other orders
        Assert.Equal(6, await ScalarAsync<int>($"SELECT units FROM stock_reservation WHERE order_id = '{order}' AND product_id = '{a}' AND status = 'active'"));
        Assert.Equal(4, (await new EfInventoryStore(db, Clock).GetAvailableAsync([a]))[a]);
        // and the smaller order can now be dispatched
        var rep = await UserAsync();
        Assert.True((await Service(db).DispatchAsync(order, new DispatchRequest(rep), user)).Succeeded);
    }

    [PgFact]
    public async Task Sending_nothing_of_a_line_gives_its_hold_back()
    {
        var a = await ProductAsync(); var b = await ProductAsync(); var user = await UserAsync();
        await ReceiveAsync(a, "B1", 100, 10); await ReceiveAsync(b, "B1", 100, 10);
        var order = await PreparingOrderAsync((a, 3), (b, 2));
        await using var db = NewDb();
        var r = await Service(db).ShortPickAsync(order, new ShortPickRequest([new PickedLine(a, 0)], "not found"), user);
        Assert.True(r.Succeeded, r.Message);
        Assert.Equal(0, await ScalarAsync<int>($"SELECT count(*) FROM stock_reservation WHERE order_id = '{order}' AND product_id = '{a}' AND status = 'active'"));
        Assert.Equal(10, (await new EfInventoryStore(db, Clock).GetAvailableAsync([a]))[a]);
    }

    private sealed class NoopAudit : IAuditWriter
    {
        public Task WriteAsync(AuditRecord record, CancellationToken ct = default) => Task.CompletedTask;
    }
}
