using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AxilRep.Application.Admin;
using AxilRep.Application.Catalog;
using AxilRep.Application.Config;
using AxilRep.Application.Inventory;
using AxilRep.Application.Orders;
using AxilRep.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AxilRep.Tests;

public class InventoryApiTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private readonly InMemoryInventoryStore _stock = new();
    private readonly FakeConfigStore _config = new() { Modules = { new ModuleInfo("warehouse", "Warehouse", "المخزن", true, 1) } };
    private readonly Guid _product = Guid.NewGuid();
    private HttpClient? _client;

    private HttpClient Client() => _client ??= factory.WithWebHostBuilder(b => b.ConfigureServices(s =>
    {
        _stock.KnownProducts.Add(_product);
        s.RemoveAll<IInventoryStore>(); s.AddSingleton<IInventoryStore>(_stock);
        s.RemoveAll<IOrderStore>(); s.AddSingleton<IOrderStore>(new InMemoryOrderStore());
        s.RemoveAll<ICompanyConfigStore>(); s.AddSingleton<ICompanyConfigStore>(_config);
        s.RemoveAll<IStockAvailability>(); s.AddSingleton<IStockAvailability, NoStockAvailability>();
        s.RemoveAll<IStockReservation>(); s.AddSingleton<IStockReservation, NoStockReservation>();
    })).CreateClient();

    private async Task<string> SignInAsync(params string[] permissions)
    {
        var email = $"{Guid.NewGuid():N}@t.com";
        factory.AddUser(email, "Passw0rd!x", permissions, ["global"]);
        var r = await Client().PostAsJsonAsync("/auth/login", new { identifier = email, password = "Passw0rd!x" });
        return (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString()!;
    }

    private Task<HttpResponseMessage> Send(HttpMethod m, string url, string? token, object? body = null)
    {
        var r = new HttpRequestMessage(m, url) { Content = body is null ? null : JsonContent.Create(body) };
        if (token is not null) r.Headers.Authorization = new("Bearer", token);
        return Client().SendAsync(r);
    }

    private static string Expiry => DateTime.UtcNow.AddDays(200).ToString("yyyy-MM-dd");

    [Fact]
    public async Task Stock_needs_sign_in_and_the_right_permission()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Get, "/inventory/stock", null)).StatusCode);
        var nobody = await SignInAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Get, "/inventory/stock", nobody)).StatusCode);
        var viewer = await SignInAsync("inventory.view");
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, "/inventory/stock", viewer)).StatusCode);
        // a viewer can look but not change anything
        var receive = new { productId = _product, batchNo = "B1", expiryDate = Expiry, units = 5 };
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, "/inventory/receive", viewer, receive)).StatusCode);
        var manager = await SignInAsync("inventory.manage");
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, "/inventory/stock", manager)).StatusCode);
    }

    [Fact]
    public async Task The_warehouse_receives_counts_writes_off_and_sets_a_minimum_over_http()
    {
        var token = await SignInAsync("inventory.manage");
        var r = await Send(HttpMethod.Post, "/inventory/receive", token, new { productId = _product, batchNo = "B1", expiryDate = Expiry, units = 20, note = "PO 77" });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var batch = await r.Content.ReadFromJsonAsync<JsonElement>();
        var id = batch.GetProperty("id").GetGuid();
        Assert.Equal(20, batch.GetProperty("units").GetInt32());

        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, "/inventory/count", token, new { batchId = id, newUnits = 18 })).StatusCode);   // note missing
        var counted = await Send(HttpMethod.Post, "/inventory/count", token, new { batchId = id, newUnits = 18, note = "two crushed" });
        Assert.Equal(18, (await counted.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("units").GetInt32());
        var off = await Send(HttpMethod.Post, "/inventory/write-off", token, new { batchId = id, units = 30, note = "expired" });
        Assert.Equal(HttpStatusCode.Conflict, off.StatusCode);

        var min = await Send(HttpMethod.Put, $"/inventory/stock/{_product}/min-level", token, new { minUnits = 25 });
        Assert.True((await min.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("low").GetBoolean());
        var level = await Send(HttpMethod.Get, $"/inventory/stock/{_product}", token);
        Assert.Equal(18, (await level.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("onHand").GetInt64());
        var batches = await Send(HttpMethod.Get, $"/inventory/stock/{_product}/batches", token);
        Assert.Equal(1, (await batches.Content.ReadFromJsonAsync<JsonElement>()).GetArrayLength());
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"/inventory/stock/{Guid.NewGuid()}", token)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, "/inventory/movements", token)).StatusCode);
    }

    [Fact]
    public async Task Stock_is_off_when_the_warehouse_module_is_off()
    {
        var token = await SignInAsync("inventory.manage");
        _config.Modules.Clear();
        _config.Modules.Add(new ModuleInfo("warehouse", "Warehouse", "المخزن", false, 1));
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, "/inventory/stock", token)).StatusCode);
    }

    [Fact]
    public async Task The_fulfilment_endpoints_need_the_fulfilment_permission_and_the_warehouse_module()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Get, "/fulfilment/orders", null)).StatusCode);
        var stockOnly = await SignInAsync("inventory.manage");
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Get, "/fulfilment/orders", stockOnly)).StatusCode);
        var keeper = await SignInAsync("fulfilment.manage");
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, "/fulfilment/orders", keeper)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Get, "/fulfilment/delivery-reps", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Get, "/fulfilment/delivery-reps", stockOnly)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"/fulfilment/orders/{Guid.NewGuid()}", keeper)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, $"/fulfilment/orders/{Guid.NewGuid()}/prepare", keeper)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Get, "/fulfilment/orders?status=requested", keeper)).StatusCode);
        _config.Modules.Clear();
        _config.Modules.Add(new ModuleInfo("warehouse", "Warehouse", "المخزن", false, 1));
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, "/fulfilment/orders", keeper)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, "/fulfilment/delivery-reps", keeper)).StatusCode);
    }
}
