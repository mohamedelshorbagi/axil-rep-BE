using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AxilRep.Application.Catalog;
using AxilRep.Application.Config;
using AxilRep.Application.Orders;
using AxilRep.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AxilRep.Tests;

public class OrderApiTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private readonly InMemoryOrderStore _store = new();
    private readonly FakeConfigStore _config = new() { Modules = { new ModuleInfo("orders", "Orders", "الطلبات", true, 1) } };
    private HttpClient? _client;
    private readonly PharmacyRef _pharmacy = new(Guid.NewGuid(), "Al Amal", Guid.NewGuid(), true);
    private Product? _product;

    private HttpClient Client() => _client ??= factory.WithWebHostBuilder(b => b.ConfigureServices(s =>
    {
        s.RemoveAll<IOrderStore>(); s.AddSingleton<IOrderStore>(_store);
        s.RemoveAll<ICompanyConfigStore>(); s.AddSingleton<ICompanyConfigStore>(_config);
    })).CreateClient();

    private Product Product()
    {
        if (_product is not null) return _product;
        _product = new Product(Guid.NewGuid(), "P1", Guid.NewGuid(), "Panadol", "بانادول", null, null, 200m, 240m, 10m, null, null, null, null, null, null, null, null, "auto", true);
        _store.Products.Add(_product);
        return _product;
    }

    private async Task<string> SignInAsync(bool pharmacy, params string[] permissions)
    {
        var email = $"{Guid.NewGuid():N}@t.com";
        var user = factory.AddUser(email, "Passw0rd!x", permissions, ["global"]);
        if (pharmacy)
        {
            if (!_store.Pharmacies.Contains(_pharmacy)) _store.Pharmacies.Add(_pharmacy);
            _store.PharmacyByUser[user.Id] = _pharmacy.Id;
        }
        var r = await Client().PostAsJsonAsync("/auth/login", new { identifier = email, password = "Passw0rd!x" });
        return (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString()!;
    }

    private Task<HttpResponseMessage> Send(HttpMethod m, string url, string? token, object? body = null)
    {
        var r = new HttpRequestMessage(m, url) { Content = body is null ? null : JsonContent.Create(body) };
        if (token is not null) r.Headers.Authorization = new("Bearer", token);
        return Client().SendAsync(r);
    }

    private object Cart(int qty = 2, string pay = "cash", Guid? clientId = null, Guid? pharmacyId = null) =>
        new { pharmacyId, paymentMethod = pay, lines = new[] { new { productId = Product().Id, qty } }, clientOrderId = clientId };

    [Fact]
    public async Task Ordering_needs_a_signed_in_user_and_the_orders_module()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Post, "/orders", null, Cart())).StatusCode);
        var token = await SignInAsync(true);
        _config.Modules.Clear();
        _config.Modules.Add(new ModuleInfo("orders", "Orders", "الطلبات", false, 1));
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, "/orders", token, Cart())).StatusCode);
    }

    [Fact]
    public async Task A_pharmacy_places_an_order_and_the_server_ignores_totals_sent_by_the_client()
    {
        var token = await SignInAsync(true);
        // the extra price fields are not part of the request and are ignored
        var body = new { paymentMethod = "cash", lines = new[] { new { productId = Product().Id, qty = 2, unitPrice = 1m } }, netTotal = 1m, net = 1m };
        var res = await Send(HttpMethod.Post, "/orders", token, body);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var orders = await res.Content.ReadFromJsonAsync<JsonElement>();
        var order = orders[0];
        Assert.Equal("requested", order.GetProperty("status").GetString());
        Assert.Equal(352.80m, order.GetProperty("net").GetDecimal());
        Assert.Equal(180m, order.GetProperty("lines")[0].GetProperty("unitNetPrice").GetDecimal());

        var read = await Send(HttpMethod.Get, $"/orders/{order.GetProperty("id").GetGuid()}", token);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
    }

    [Fact]
    public async Task The_quote_returns_the_price_without_saving()
    {
        var token = await SignInAsync(true);
        var res = await Send(HttpMethod.Post, "/orders/quote", token, Cart());
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal(352.80m, (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("main").GetProperty("price").GetProperty("net").GetDecimal());
        Assert.Empty(_store.Placed);
    }

    [Fact]
    public async Task Sending_the_same_client_order_id_twice_gives_the_same_order()
    {
        var token = await SignInAsync(true);
        var id = Guid.NewGuid();
        var a = await (await Send(HttpMethod.Post, "/orders", token, Cart(clientId: id))).Content.ReadFromJsonAsync<JsonElement>();
        var b = await (await Send(HttpMethod.Post, "/orders", token, Cart(clientId: id))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(a[0].GetProperty("id").GetGuid(), b[0].GetProperty("id").GetGuid());
        Assert.Single(_store.Placed);
    }

    [Fact]
    public async Task Bad_input_is_a_400_and_a_foreign_pharmacy_is_a_403()
    {
        var token = await SignInAsync(true);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, "/orders", token, Cart(pay: "bank"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, "/orders", token, Cart(qty: 0))).StatusCode);
        var other = new PharmacyRef(Guid.NewGuid(), "Other", null, true);
        _store.Pharmacies.Add(other);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, "/orders", token, Cart(pharmacyId: other.Id))).StatusCode);
    }

    [Fact]
    public async Task Staff_with_the_permission_order_for_a_pharmacy_and_an_account_with_no_pharmacy_is_refused()
    {
        _store.Pharmacies.Add(_pharmacy);
        var staff = await SignInAsync(false, "orders.place_for_pharmacy");
        var res = await Send(HttpMethod.Post, "/orders", staff, Cart(pharmacyId: _pharmacy.Id));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.True((await res.Content.ReadFromJsonAsync<JsonElement>())[0].GetProperty("placedByRep").GetBoolean());

        var plain = await SignInAsync(false);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, "/orders", plain, Cart(pharmacyId: _pharmacy.Id))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, "/orders", plain, Cart())).StatusCode);
    }

    [Fact]
    public async Task Saved_carts_and_reorder_work_over_http()
    {
        var token = await SignInAsync(true);
        var create = await Send(HttpMethod.Post, "/saved-carts", token, new { name = "Monthly", lines = new[] { new { productId = Product().Id, qty = 3 } } });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var id = (await create.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, "/saved-carts", token, new { name = "monthly", lines = new[] { new { productId = Product().Id, qty = 1 } } })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, $"/saved-carts/{id}", token)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Put, $"/saved-carts/{id}", token, new { name = "Weekly", lines = new[] { new { productId = Product().Id, qty = 1 } } })).StatusCode);
        Assert.Single((await (await Send(HttpMethod.Get, "/saved-carts", token)).Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray());

        var order = (await (await Send(HttpMethod.Post, "/orders", token, Cart())).Content.ReadFromJsonAsync<JsonElement>())[0].GetProperty("id").GetGuid();
        var reorder = await Send(HttpMethod.Post, $"/orders/{order}/reorder", token);
        Assert.Equal(HttpStatusCode.OK, reorder.StatusCode);
        Assert.Equal(2, (await reorder.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("lines")[0].GetProperty("qty").GetInt32());

        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Delete, $"/saved-carts/{id}", token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"/saved-carts/{id}", token)).StatusCode);
    }

    [Fact]
    public async Task A_pharmacy_lists_tracks_and_cancels_its_order_over_http()
    {
        var token = await SignInAsync(true);
        var placed = (await (await Send(HttpMethod.Post, "/orders", token, Cart())).Content.ReadFromJsonAsync<JsonElement>())[0];
        var id = placed.GetProperty("id").GetGuid();

        var list = await (await Send(HttpMethod.Get, "/orders?status=requested&take=5", token)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, list.GetProperty("total").GetInt32());
        Assert.Equal(id, list.GetProperty("items")[0].GetProperty("id").GetGuid());

        var cancel = await Send(HttpMethod.Post, $"/orders/{id}/cancel", token, new { reason = "changed my mind" });
        Assert.Equal(HttpStatusCode.OK, cancel.StatusCode);
        Assert.Equal("cancelled", (await cancel.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());

        var timeline = await (await Send(HttpMethod.Get, $"/orders/{id}/timeline", token)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, timeline.GetArrayLength());
        Assert.Equal("cancelled", timeline[1].GetProperty("toStatus").GetString());

        // cancelling again is a conflict, an unknown order is 404, a bad filter is 400
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, $"/orders/{id}/cancel", token, new { })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, $"/orders/{Guid.NewGuid()}/cancel", token, new { })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Get, "/orders?status=nonsense", token)).StatusCode);
    }

    [Fact]
    public async Task Tracking_endpoints_need_a_signed_in_user()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Get, "/orders", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Get, $"/orders/{Guid.NewGuid()}/timeline", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Post, $"/orders/{Guid.NewGuid()}/cancel", null, new { })).StatusCode);
    }
}
