using AxilRep.Application.Orders;
using AxilRep.Application.Pricing;
using AxilRep.Application.Returns;
using AxilRep.Infrastructure.Inventory;
using AxilRep.Infrastructure.OnBehalf;
using AxilRep.Infrastructure.Orders;
using AxilRep.Infrastructure.Persistence;
using AxilRep.Infrastructure.Pricing;
using AxilRep.Infrastructure.Returns;
using AxilRep.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Tests;

/// <summary>Real PostgreSQL tests (AXILR_TEST_DB): what a rep orders or returns for a pharmacy is traced in the audit log and shown on the on-behalf list.</summary>
public class OnBehalfTests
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

    private static async Task<Guid> UserAsync()
    {
        var id = Guid.NewGuid();
        await ExecAsync($"INSERT INTO app_user (id, full_name, email, is_active) VALUES ('{id}', 'U {Tag()}', '{id:N}@t.com', true)");
        return id;
    }

    private static async Task<(Guid Pharmacy, Guid User, Guid Area)> PharmacyAsync()
    {
        var area = Guid.NewGuid(); var ph = Guid.NewGuid(); var user = await UserAsync();
        await ExecAsync($"INSERT INTO area (id, code, name_en, name_ar) VALUES ('{area}', 'O{Tag()}', 'A', 'أ')");
        await ExecAsync($"INSERT INTO pharmacy (id, system_code, name, area_id, app_user_id, app_registered) VALUES ('{ph}', 'OB{ph:N}', 'Ph {Tag()}', '{area}', '{user}', true)");
        return (ph, user, area);
    }

    private static async Task<Guid> ProductAsync()
    {
        var line = Guid.NewGuid(); var p = Guid.NewGuid();
        await ExecAsync($"INSERT INTO product_line (id, code, name_en, name_ar) VALUES ('{line}', 'L{Tag()}', 'L', 'ل')");
        await ExecAsync($"INSERT INTO product (id, code, line_id, name_en, name_ar, pharmacy_price, public_price) VALUES ('{p}', 'P{Tag()}', '{line}', 'P', 'ص', 100, 120)");
        return p;
    }

    private static OrderService Orders(AxilDbContext db) =>
        new(new EfOrderStore(db), new PricingService(new EfPricingStore(db, TimeProvider.System)), new FakeStock(), new NoStockReservation(), new NoPointsBalance(), new RecordingEvents());

    [PgFact]
    public async Task An_order_a_rep_places_for_a_pharmacy_is_audited_with_who_acted_for_whom_and_the_pharmacys_own_order_is_not()
    {
        var (ph, phUser, area) = await PharmacyAsync(); var rep = await UserAsync(); var p = await ProductAsync();
        await using var db = NewDb(); var svc = Orders(db);

        var byRep = await svc.PlaceAsync(new PlaceOrderRequest(ph, PaymentMethod.Cash, [new(p, 2)]), new OrderCaller(rep, true, [$"area:{area}"]), default, "10.0.0.7");
        Assert.True(byRep.Succeeded, byRep.Message);
        var id = byRep.Value![0].Id;
        Assert.Equal(1L, await ScalarAsync<long>($"SELECT count(*) FROM audit_log WHERE action = 'order.place_on_behalf' AND entity_id = '{id}' AND actor_user_id = '{rep}' AND on_behalf_of_user_id = '{phUser}' AND ip_address = '10.0.0.7'"));
        Assert.Equal(ph.ToString(), await ScalarAsync<string>($"SELECT after_data ->> 'pharmacyId' FROM audit_log WHERE action = 'order.place_on_behalf' AND entity_id = '{id}'"));

        var own = await svc.PlaceAsync(new PlaceOrderRequest(null, PaymentMethod.Cash, [new(p, 1)]), new OrderCaller(phUser, false, []));
        Assert.True(own.Succeeded, own.Message);
        Assert.Equal(0L, await ScalarAsync<long>($"SELECT count(*) FROM audit_log WHERE entity_id = '{own.Value![0].Id}'"));

        // a replay of the same client order id does not write a second trace
        var cid = Guid.NewGuid();
        var req = new PlaceOrderRequest(ph, PaymentMethod.Cash, [new(p, 1)], 0, null, cid);
        await svc.PlaceAsync(req, new OrderCaller(rep, true, [$"area:{area}"]));
        await svc.PlaceAsync(req, new OrderCaller(rep, true, [$"area:{area}"]));
        Assert.Equal(1L, await ScalarAsync<long>($"SELECT count(*) FROM audit_log WHERE entity_id = '{cid}'"));
    }

    [PgFact]
    public async Task A_rep_outside_the_pharmacys_area_cannot_order_and_leaves_no_trace()
    {
        var (ph, _, _) = await PharmacyAsync(); var rep = await UserAsync(); var p = await ProductAsync();
        await using var db = NewDb();
        var r = await Orders(db).PlaceAsync(new PlaceOrderRequest(ph, PaymentMethod.Cash, [new(p, 1)]), new OrderCaller(rep, true, [$"area:{Guid.NewGuid()}"]));
        Assert.Equal(AxilRep.Application.Admin.AdminError.Forbidden, r.Error);
        Assert.Equal(0L, await ScalarAsync<long>($"SELECT count(*) FROM audit_log WHERE actor_user_id = '{rep}'"));
    }

    [PgFact]
    public async Task A_return_a_rep_submits_for_a_pharmacy_is_audited_on_behalf_and_the_list_is_scoped_by_area()
    {
        var (ph, phUser, area) = await PharmacyAsync(); var rep = await UserAsync(); var p = await ProductAsync();
        await using var db = NewDb();
        var returns = new ReturnService(new EfReturnStore(db), new EfOrderStore(db), new NoStockReservation(), new EfInventoryStore(db, TimeProvider.System), new RecordingEvents());
        var line = new ReturnLineInput(p, 2, new DateOnly(2026, 10, 1), "B1");
        var r = await returns.SubmitAsync(new SubmitReturnRequest(ph, null, null, [line]), new ReturnCaller(rep, true, [$"area:{area}"]), "10.0.0.8");
        Assert.True(r.Succeeded, r.Message);
        var own = await returns.SubmitAsync(new SubmitReturnRequest(null, null, null, [line]), new ReturnCaller(phUser, false, []), null);
        Assert.True(own.Succeeded, own.Message);

        Assert.Equal(1L, await ScalarAsync<long>($"SELECT count(*) FROM audit_log WHERE action = 'return.submit_on_behalf' AND actor_user_id = '{rep}' AND on_behalf_of_user_id = '{phUser}' AND after_data ->> 'pharmacyId' = '{ph}'"));
        Assert.Equal(1L, await ScalarAsync<long>($"SELECT count(*) FROM audit_log WHERE action = 'return.submit' AND actor_user_id = '{phUser}' AND on_behalf_of_user_id IS NULL"));

        var svc = new OnBehalfService(new EfOnBehalfStore(db));
        var mine = await svc.ListAsync(new OnBehalfQuery(null, null, rep, null, 0, 20), new DeskCaller(Guid.NewGuid(), [$"area:{area}"]));
        var item = Assert.Single(mine.Value!.Items);
        Assert.Equal(("return.submit_on_behalf", ph, rep, phUser), (item.Action, item.PharmacyId, item.ActorId, item.OnBehalfOfUserId));
        Assert.NotNull(item.ActorName);
        var other = await svc.ListAsync(new OnBehalfQuery(null, null, rep, null, 0, 20), new DeskCaller(Guid.NewGuid(), [$"area:{Guid.NewGuid()}"]));
        Assert.Empty(other.Value!.Items);
        Assert.Equal(AxilRep.Application.Admin.AdminError.Invalid, (await svc.ListAsync(new OnBehalfQuery(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(-1), null, null, 0, 20), new DeskCaller(Guid.NewGuid(), []))).Error);
    }
}
