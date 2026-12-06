using AxilRep.Application.Catalog;
using AxilRep.Application.Orders;
using AxilRep.Application.Pricing;
using AxilRep.Infrastructure.Orders;
using AxilRep.Infrastructure.Persistence;
using AxilRep.Infrastructure.Pricing;
using AxilRep.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Tests;

/// <summary>Real PostgreSQL tests (AXILR_TEST_DB): the order, its split pre-order, lines, history and saved carts are written and read back as the schema expects.</summary>
public class EfOrderStoreTests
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

    private static async Task<(Guid Pharmacy, Guid User)> PharmacyAsync()
    {
        var pid = Guid.NewGuid(); var uid = Guid.NewGuid();
        await ExecAsync($"INSERT INTO app_user (id, full_name, email) VALUES ('{uid}', 'Pharm', '{uid:N}@t.com'); " +
                        $"INSERT INTO pharmacy (id, system_code, name, app_user_id, app_registered) VALUES ('{pid}', 'T{Tag()}', 'Al Amal', '{uid}', true)");
        return (pid, uid);
    }

    private static async Task<Guid> ProductAsync(decimal price = 100m, decimal discount = 0m, string code = "")
    {
        var line = Guid.NewGuid(); var id = Guid.NewGuid();
        await ExecAsync($"INSERT INTO product_line (id, code, name_en, name_ar) VALUES ('{line}', 'L{Tag()}', 'Line', 'خط'); " +
                        $"INSERT INTO product (id, code, line_id, name_en, name_ar, pharmacy_price, public_price, product_discount_pct) " +
                        $"VALUES ('{id}', '{(code.Length > 0 ? code : "P" + Tag())}', '{line}', 'Panadol', 'بانادول', {price}, {price + 20}, {discount})");
        return id;
    }

    private static async Task<OrderService> ServiceAsync(AxilDbContext db, Dictionary<Guid, int>? stock = null)
    {
        var fake = new FakeStock();
        foreach (var s in stock ?? []) fake.Levels[s.Key] = s.Value;
        return new OrderService(new EfOrderStore(db), new PricingService(new EfPricingStore(db, TimeProvider.System)), fake, new NoStockReservation(), new NoPointsBalance(), new RecordingEvents());
    }

    [PgFact]
    public async Task A_split_order_is_stored_with_its_lines_history_and_a_readable_number()
    {
        var (pharmacy, user) = await PharmacyAsync();
        var inStock = await ProductAsync(200m, 10m);
        var out_ = await ProductAsync(50m);
        await using var db = NewDb();
        var svc = await ServiceAsync(db, new() { [out_] = 0 });

        var r = await svc.PlaceAsync(new PlaceOrderRequest(null, PaymentMethod.Cash, [new(inStock, 2), new(out_, 4)]), new OrderCaller(user, false, []));
        Assert.True(r.Succeeded, r.Message);
        var (main, pre) = (r.Value![0], r.Value[1]);

        Assert.True(main.OrderNo > 0 && pre.OrderNo > main.OrderNo);
        Assert.Equal(("requested", 400m, 40m, 7.20m, 352.80m), (main.Status, main.Gross, main.ProductDiscount, main.CashDiscount, main.Net));
        Assert.Equal(180m, main.Lines[0].UnitNetPrice);
        Assert.Equal(("preorder", main.Id), (pre.Status, pre.ParentOrderId));
        Assert.Equal((200m, 4m), (pre.Gross, pre.CashDiscount));

        Assert.Equal(2L, await ScalarAsync<long>($"SELECT count(*) FROM order_status_history WHERE order_id IN ('{main.Id}', '{pre.Id}') AND from_status IS NULL AND changed_by = '{user}'"));
        Assert.Equal(2L, await ScalarAsync<long>($"SELECT count(*) FROM order_line WHERE order_id IN ('{main.Id}', '{pre.Id}')"));
    }

    [PgFact]
    public async Task Placing_the_same_client_order_id_twice_returns_the_first_orders()
    {
        var (_, user) = await PharmacyAsync();
        var product = await ProductAsync();
        await using var db = NewDb();
        var svc = await ServiceAsync(db);
        var id = Guid.NewGuid();
        var req = new PlaceOrderRequest(null, PaymentMethod.Credit, [new(product, 1)], 0, null, id);
        var caller = new OrderCaller(user, false, []);
        var first = await svc.PlaceAsync(req, caller);
        var second = await svc.PlaceAsync(req, caller);
        Assert.Equal(id, first.Value![0].Id);
        Assert.Equal(id, second.Value![0].Id);
        Assert.Equal(1L, await ScalarAsync<long>($"SELECT count(*) FROM customer_order WHERE id = '{id}'"));
    }

    [PgFact]
    public async Task A_racing_duplicate_insert_is_reported_as_false_and_leaves_one_order()
    {
        var (pharmacy, user) = await PharmacyAsync();
        var product = await ProductAsync();
        await using var db = NewDb();
        var svc = await ServiceAsync(db);
        var plan = (await svc.QuoteAsync(new PlaceOrderRequest(null, PaymentMethod.Credit, [new(product, 1)]), new OrderCaller(user, false, []))).Value!;
        var id = Guid.NewGuid();
        var order = new NewOrder(id, pharmacy, user, false, null, OrderStatus.Requested, PaymentMethod.Credit, null, plan.Main!.Price);
        await using var db2 = NewDb();
        Assert.True(await new EfOrderStore(db).PlaceAsync([order], default));
        Assert.False(await new EfOrderStore(db2).PlaceAsync([order], default));
        Assert.Equal(1L, await ScalarAsync<long>($"SELECT count(*) FROM order_line WHERE order_id = '{id}'"));
    }

    [PgFact]
    public async Task A_failed_save_leaves_no_half_written_order()
    {
        var (pharmacy, user) = await PharmacyAsync();
        var product = await ProductAsync();
        await using var db = NewDb();
        var svc = await ServiceAsync(db);
        var plan = (await svc.QuoteAsync(new PlaceOrderRequest(null, PaymentMethod.Credit, [new(product, 1)]), new OrderCaller(user, false, []))).Value!;
        var id = Guid.NewGuid();
        // a credit order with a cash discount breaks a database check, after the order row was written
        var bad = plan.Main!.Price with { CashDiscountPct = 2m, CashDiscount = 2m };
        var order = new NewOrder(id, pharmacy, user, false, null, OrderStatus.Requested, PaymentMethod.Credit, null, bad);
        await Assert.ThrowsAnyAsync<Exception>(() => new EfOrderStore(db).PlaceAsync([order], default));
        Assert.Equal(0L, await ScalarAsync<long>($"SELECT count(*) FROM customer_order WHERE id = '{id}'"));
    }

    [PgFact]
    public async Task Saved_carts_round_trip_and_the_name_is_unique_ignoring_case_and_spaces()
    {
        var (_, user) = await PharmacyAsync();
        var a = await ProductAsync(); var b = await ProductAsync();
        await using var db = NewDb();
        var svc = await ServiceAsync(db);
        var caller = new OrderCaller(user, false, []);

        var made = await svc.CreateCartAsync(new SavedCartInput(null, "Monthly", [new(a, 3), new(b, 1)]), caller);
        Assert.True(made.Succeeded, made.Message);
        Assert.Equal(2, made.Value!.Lines.Count);
        Assert.Equal(AxilRep.Application.Admin.AdminError.Conflict, (await svc.CreateCartAsync(new SavedCartInput(null, " MONTHLY ", [new(a, 1)]), caller)).Error);

        var updated = await svc.UpdateCartAsync(made.Value.Id!.Value, new SavedCartInput(null, "Weekly", [new(b, 7)]), caller);
        Assert.True(updated.Succeeded, updated.Message);
        var read = (await svc.GetCartAsync(made.Value.Id.Value, caller)).Value!;
        Assert.Equal(("Weekly", 1, 7), (read.Name, read.Lines.Count, read.Lines[0].Qty));

        Assert.True((await svc.DeleteCartAsync(made.Value.Id.Value, caller)).Succeeded);
        Assert.Equal(0L, await ScalarAsync<long>($"SELECT count(*) FROM saved_cart_line WHERE cart_id = '{made.Value.Id}'"));
        Assert.Empty((await svc.ListCartsAsync(null, caller)).Value!);
    }

    private static async Task<OrderService> ServiceWithAsync(AxilDbContext db, RecordingReservation? reservation = null) =>
        new(new EfOrderStore(db), new PricingService(new EfPricingStore(db, TimeProvider.System)), new FakeStock(), reservation ?? new RecordingReservation(), new NoPointsBalance(), new RecordingEvents());

    [PgFact]
    public async Task Cancelling_writes_the_status_the_reason_and_a_history_row_and_the_list_and_timeline_read_them_back()
    {
        var (_, user) = await PharmacyAsync();
        var product = await ProductAsync();
        await using var db = NewDb();
        var reservation = new RecordingReservation();
        var svc = await ServiceWithAsync(db, reservation);
        var caller = new OrderCaller(user, false, []);
        var order = (await svc.PlaceAsync(new PlaceOrderRequest(null, PaymentMethod.Cash, [new(product, 1)]), caller)).Value![0];
        var keep = (await svc.PlaceAsync(new PlaceOrderRequest(null, PaymentMethod.Cash, [new(product, 2)]), caller)).Value![0];

        var cancelled = await svc.CancelAsync(order.Id, new CancelOrderRequest("by mistake"), caller);
        Assert.True(cancelled.Succeeded, cancelled.Message);
        Assert.Equal([order.Id], reservation.Released);
        Assert.Equal("by mistake", await ScalarAsync<string>($"SELECT cancel_reason FROM customer_order WHERE id = '{order.Id}'"));
        Assert.Equal(1L, await ScalarAsync<long>($"SELECT count(*) FROM order_status_history WHERE order_id = '{order.Id}' AND from_status = 'requested' AND to_status = 'cancelled' AND changed_by = '{user}'"));

        var timeline = (await svc.TimelineAsync(order.Id, caller)).Value!;
        Assert.Equal(["requested", "cancelled"], timeline.Select(t => t.ToStatus));
        Assert.All(timeline, t => Assert.True(t.ByPharmacy));

        var list = (await svc.ListAsync(null, null, null, null, caller)).Value!;
        Assert.Equal(2, list.Total);
        Assert.Equal(keep.Id, list.Items[0].Id);   // newest first
        Assert.Equal(1, list.Items[0].LineCount);
        Assert.Equal([order.Id], (await svc.ListAsync(null, "cancelled", null, null, caller)).Value!.Items.Select(i => i.Id));
    }

    [PgFact]
    public async Task Only_one_of_two_people_moving_the_same_order_wins()
    {
        var (_, user) = await PharmacyAsync();
        var product = await ProductAsync();
        await using var db = NewDb();
        var svc = await ServiceWithAsync(db);
        var order = (await svc.PlaceAsync(new PlaceOrderRequest(null, PaymentMethod.Cash, [new(product, 1)]), new OrderCaller(user, false, []))).Value![0];
        await using var a = NewDb();
        await using var b = NewDb();
        Assert.True(await new EfOrderStore(a).TransitionAsync(order.Id, "requested", "accepted", null, null));
        Assert.False(await new EfOrderStore(b).TransitionAsync(order.Id, "requested", "cancelled", user, null));
        Assert.Equal("accepted", await ScalarAsync<string>($"SELECT status FROM customer_order WHERE id = '{order.Id}'"));
        Assert.Equal(0L, await ScalarAsync<long>($"SELECT count(*) FROM order_status_history WHERE order_id = '{order.Id}' AND to_status = 'cancelled'"));
    }

    [PgFact]
    public async Task The_application_lifecycle_matches_the_database_trigger_for_every_pair_of_statuses()
    {
        var (_, user) = await PharmacyAsync();
        var product = await ProductAsync();
        await using var db = NewDb();
        var svc = await ServiceWithAsync(db);
        var caller = new OrderCaller(user, false, []);
        foreach (var from in OrderStatus.All)
        foreach (var to in OrderStatus.All.Where(t => t != from))   // writing the same status again is not a move
        {
            // a fresh order forced into the starting status without going through the trigger's insert rule
            var order = (await svc.PlaceAsync(new PlaceOrderRequest(null, PaymentMethod.Cash, [new(product, 1)]), caller)).Value![0];
            await ExecAsync($"ALTER TABLE customer_order DISABLE TRIGGER USER; UPDATE customer_order SET status = '{from}', reject_reason = 'r' WHERE id = '{order.Id}'; ALTER TABLE customer_order ENABLE TRIGGER USER");
            var allowedByDb = true;
            try { await ExecAsync($"UPDATE customer_order SET status = '{to}', reject_reason = 'r' WHERE id = '{order.Id}'"); }
            catch (PostgresException) { allowedByDb = false; }
            Assert.True(allowedByDb == OrderStateMachine.CanMove(from, to), $"{from} -> {to}: database {allowedByDb}, application {OrderStateMachine.CanMove(from, to)}");
        }
    }
}
