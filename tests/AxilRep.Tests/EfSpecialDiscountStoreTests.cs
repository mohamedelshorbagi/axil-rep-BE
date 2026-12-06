using AxilRep.Application.Admin;
using AxilRep.Application.Orders;
using AxilRep.Application.Pricing;
using AxilRep.Infrastructure.Orders;
using AxilRep.Infrastructure.Persistence;
using AxilRep.Infrastructure.Pricing;
using AxilRep.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Tests;

/// <summary>Real PostgreSQL tests (AXILR_TEST_DB, schema V008): a special discount is asked, decided and recorded the way the schema's guard trigger expects.</summary>
public class EfSpecialDiscountStoreTests
{
    private static string Conn => Environment.GetEnvironmentVariable(PgFactAttribute.EnvVar)!;
    private static AxilDbContext NewDb() => new(new DbContextOptionsBuilder<AxilDbContext>().UseNpgsql(Conn).Options);
    private static string Tag() => Guid.NewGuid().ToString("N")[..8];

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
        return (T)(await new NpgsqlCommand(sql, c).ExecuteScalarAsync())!;
    }

    private static async Task<Guid> UserAsync(string name)
    {
        var id = Guid.NewGuid();
        await ExecAsync($"INSERT INTO app_user (id, full_name, email) VALUES ('{id}', '{name}', '{id:N}@t.com')");
        return id;
    }

    private static async Task<(Guid Pharmacy, Guid User)> PharmacyAsync()
    {
        var pid = Guid.NewGuid(); var uid = Guid.NewGuid();
        await ExecAsync($"INSERT INTO app_user (id, full_name, email) VALUES ('{uid}', 'Pharm', '{uid:N}@t.com'); " +
                        $"INSERT INTO pharmacy (id, system_code, name, app_user_id, app_registered, phone) VALUES ('{pid}', 'T{Tag()}', 'Al Amal', '{uid}', true, '01000000000')");
        return (pid, uid);
    }

    private static async Task<Guid> ProductAsync(decimal price)
    {
        var line = Guid.NewGuid(); var id = Guid.NewGuid();
        await ExecAsync($"INSERT INTO product_line (id, code, name_en, name_ar) VALUES ('{line}', 'L{Tag()}', 'Line', 'خط'); " +
                        $"INSERT INTO product (id, code, line_id, name_en, name_ar, pharmacy_price, public_price, product_discount_pct) " +
                        $"VALUES ('{id}', 'P{Tag()}', '{line}', 'Panadol', 'بانادول', {price}, {price + 20}, 0)");
        return id;
    }

    private sealed record Setup(OrderService Orders, SpecialDiscountService Special, OrderCaller Pharmacist, Guid OrderId, RecordingSpecialDiscountEvents Events);

    private static async Task<Setup> SetupAsync(AxilDbContext db, int qty = 60)
    {
        var (pharmacy, user) = await PharmacyAsync();
        var product = await ProductAsync(100m);
        var store = new EfOrderStore(db);
        var pricing = new PricingService(new EfPricingStore(db, TimeProvider.System));
        var fake = new FakeStock();
        fake.Levels[product] = 1000;
        var orders = new OrderService(store, pricing, fake, new NoStockReservation(), new NoPointsBalance(), new RecordingEvents());
        var events = new RecordingSpecialDiscountEvents();
        var special = new SpecialDiscountService(store, new EfSpecialDiscountStore(db, TimeProvider.System), pricing, new RecordingEvents(), events);
        var caller = new OrderCaller(user, false, []);
        var r = await orders.PlaceAsync(new PlaceOrderRequest(null, PaymentMethod.Cash, [new(product, qty)]), caller);
        Assert.True(r.Succeeded, r.Message);
        return new Setup(orders, special, caller, r.Value![0].Id, events);
    }

    [PgFact]
    public async Task A_request_is_stored_pending_and_the_order_waits()
    {
        await using var db = NewDb();
        var s = await SetupAsync(db);   // 60 x 100 = 6000, 5880 after cash: above 5000
        var ask = await s.Special.AskAsync(s.OrderId, new AskSpecialDiscountRequest("regular"), s.Pharmacist);
        Assert.True(ask.Succeeded, ask.Message);
        Assert.Equal("awaiting", await ScalarAsync<string>($"SELECT status FROM customer_order WHERE id = '{s.OrderId}'"));
        Assert.Equal("pending", await ScalarAsync<string>($"SELECT status FROM special_discount_request WHERE order_id = '{s.OrderId}'"));
        Assert.Equal(1L, await ScalarAsync<long>($"SELECT count(*) FROM order_status_history WHERE order_id = '{s.OrderId}' AND to_status = 'awaiting'"));
    }

    [PgFact]
    public async Task Asking_twice_is_a_conflict_even_from_two_connections()
    {
        await using var db = NewDb();
        await using var db2 = NewDb();
        var s = await SetupAsync(db);
        var other = new SpecialDiscountService(new EfOrderStore(db2), new EfSpecialDiscountStore(db2, TimeProvider.System), new PricingService(new EfPricingStore(db2, TimeProvider.System)), new RecordingEvents(), s.Events);
        Assert.True((await s.Special.AskAsync(s.OrderId, new AskSpecialDiscountRequest(null), s.Pharmacist)).Succeeded);
        Assert.Equal(AdminError.Conflict, (await other.AskAsync(s.OrderId, new AskSpecialDiscountRequest(null), s.Pharmacist)).Error);
        Assert.Equal(1L, await ScalarAsync<long>($"SELECT count(*) FROM special_discount_request WHERE order_id = '{s.OrderId}'"));
    }

    [PgFact]
    public async Task Approving_saves_the_discount_net_and_history_and_returns_the_order_to_requested()
    {
        await using var db = NewDb();
        var s = await SetupAsync(db);
        await s.Special.AskAsync(s.OrderId, new AskSpecialDiscountRequest(null), s.Pharmacist);
        var manager = await UserAsync("Manager");
        var r = await s.Special.ApproveAsync(s.OrderId, new DecideSpecialDiscountRequest("percent", 10, null), new DeskCaller(manager, ["global"]));
        Assert.True(r.Succeeded, r.Message);
        // 6000 - 120 cash = 5880; 10% = 588.00; net 5292.00
        Assert.Equal((588m, 5292m), (r.Value!.Order.SpecialDiscount, r.Value.Order.Net));
        Assert.Equal(10m, await ScalarAsync<decimal>($"SELECT special_discount_value FROM customer_order WHERE id = '{s.OrderId}'"));
        Assert.Equal(5292m, await ScalarAsync<decimal>($"SELECT net_total FROM customer_order WHERE id = '{s.OrderId}'"));
        Assert.Equal("requested", await ScalarAsync<string>($"SELECT status FROM customer_order WHERE id = '{s.OrderId}'"));
        Assert.Equal("approved", await ScalarAsync<string>($"SELECT status FROM special_discount_request WHERE order_id = '{s.OrderId}'"));
        Assert.Equal(manager, await ScalarAsync<Guid>($"SELECT decided_by FROM special_discount_request WHERE order_id = '{s.OrderId}'"));
        // decided requests cannot be decided again
        Assert.Equal(AdminError.Conflict, (await s.Special.RejectAsync(s.OrderId, new DecideSpecialDiscountRequest(null, null, "late"), new DeskCaller(manager, ["global"]))).Error);
    }

    [PgFact]
    public async Task Rejecting_keeps_the_price_and_records_the_reason()
    {
        await using var db = NewDb();
        var s = await SetupAsync(db);
        await s.Special.AskAsync(s.OrderId, new AskSpecialDiscountRequest(null), s.Pharmacist);
        var manager = await UserAsync("Manager");
        var r = await s.Special.RejectAsync(s.OrderId, new DecideSpecialDiscountRequest(null, null, "margin too low"), new DeskCaller(manager, ["global"]));
        Assert.True(r.Succeeded, r.Message);
        Assert.Equal(5880m, r.Value!.Order.Net);
        Assert.Equal("margin too low", await ScalarAsync<string>($"SELECT reject_reason FROM special_discount_request WHERE order_id = '{s.OrderId}'"));
        Assert.Equal("requested", await ScalarAsync<string>($"SELECT status FROM customer_order WHERE id = '{s.OrderId}'"));
    }

    [PgFact]
    public async Task A_cancelled_order_drops_out_of_the_pending_queue_and_cannot_be_decided()
    {
        await using var db = NewDb();
        var s = await SetupAsync(db);
        await s.Special.AskAsync(s.OrderId, new AskSpecialDiscountRequest(null), s.Pharmacist);
        Assert.True((await s.Orders.CancelAsync(s.OrderId, new CancelOrderRequest("changed my mind"), s.Pharmacist)).Succeeded);
        var queue = await s.Special.ListAsync("pending", null, null, new DeskCaller(Guid.NewGuid(), ["global"]));
        Assert.DoesNotContain(queue.Value!.Items, i => i.OrderId == s.OrderId);
        var r = await s.Special.ApproveAsync(s.OrderId, new DecideSpecialDiscountRequest("egp", 10, null), new DeskCaller(await UserAsync("M"), ["global"]));
        Assert.Equal(AdminError.Conflict, r.Error);
    }

    [PgFact]
    public async Task The_pending_queue_shows_the_request_with_pharmacy_and_note()
    {
        await using var db = NewDb();
        var s = await SetupAsync(db);
        await s.Special.AskAsync(s.OrderId, new AskSpecialDiscountRequest("big pharmacy"), s.Pharmacist);
        var q = await s.Special.ListAsync("pending", null, null, new DeskCaller(Guid.NewGuid(), ["global"]));
        var item = Assert.Single(q.Value!.Items, i => i.OrderId == s.OrderId);
        Assert.Equal(("Al Amal", "big pharmacy", 5880m), (item.PharmacyName, item.Note, item.OrderNet));
    }
}
