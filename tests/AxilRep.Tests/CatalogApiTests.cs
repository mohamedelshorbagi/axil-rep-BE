using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AxilRep.Application.Catalog;
using AxilRep.Application.Config;
using AxilRep.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AxilRep.Tests;

public class CatalogApiTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private readonly FakeConfigStore _config = new() { Modules = { new ModuleInfo("catalog", "Catalog", "الكتالوج", true, 1) } };
    private readonly InMemoryProductStore _products = new() { Lines = { Guid.NewGuid() } };
    private readonly FakeStock _stock = new();
    private HttpClient? _client;

    private HttpClient Client() => _client ??= factory.WithWebHostBuilder(b => b.ConfigureServices(s =>
    {
        s.RemoveAll<ICompanyConfigStore>(); s.AddSingleton<ICompanyConfigStore>(_config);
        s.RemoveAll<IProductStore>(); s.AddSingleton<IProductStore>(_products);
        s.RemoveAll<IStockAvailability>(); s.AddSingleton<IStockAvailability>(_stock);
    })).CreateClient();

    private async Task<string> SignInAsync(params string[] permissions)
    {
        var email = $"{Guid.NewGuid():N}@t.com";
        factory.AddUser(email, "Passw0rd!x", permissions, []);
        var r = await Client().PostAsJsonAsync("/auth/login", new { identifier = email, password = "Passw0rd!x" });
        return (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString()!;
    }

    private Task<HttpResponseMessage> Send(HttpMethod m, string url, string? token, object? body = null)
    {
        var r = new HttpRequestMessage(m, url) { Content = body is null ? null : JsonContent.Create(body) };
        if (token is not null) r.Headers.Authorization = new("Bearer", token);
        return Client().SendAsync(r);
    }

    private object Body(string code = "P1", decimal pharmacy = 100m) => new { code, lineId = _products.Lines.First(), nameEn = "Panadol", nameAr = "بانادول", pharmacyPrice = pharmacy, publicPrice = 120m };


    [Fact]
    public async Task Everything_needs_sign_in_and_writes_need_their_permission()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Get, "/catalog/products", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Post, "/admin/products", null, Body())).StatusCode);
        var plain = await SignInAsync();
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, "/catalog/products", plain)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, "/admin/products", plain, Body())).StatusCode);
        var id = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Put, $"/admin/products/{id}", plain, Body())).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Put, $"/admin/products/{id}/availability", plain, new { value = "auto" })).StatusCode);
    }

    [Fact]
    public async Task A_manager_creates_edits_and_everyone_sees_the_change_with_the_pre_order_flag()
    {
        var mgr = await SignInAsync("catalog.manage");
        var user = await SignInAsync();

        var created = await Send(HttpMethod.Post, "/admin/products", mgr, Body("A1"));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, "/admin/products", mgr, Body("A1"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, "/admin/products", mgr, Body("A2", -5m))).StatusCode);

        _stock.Levels[id] = 0;
        var seen = await (await Send(HttpMethod.Get, $"/catalog/products/{id}", user)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(seen.GetProperty("preOrder").GetBoolean());
        Assert.Equal(100m, seen.GetProperty("pharmacyPrice").GetDecimal());

        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Put, $"/admin/products/{id}", mgr, Body("A1", 80m))).StatusCode);
        var list = await (await Send(HttpMethod.Get, "/catalog/products", user)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(80m, list.GetProperty("items")[0].GetProperty("pharmacyPrice").GetDecimal());
        Assert.Equal(1, list.GetProperty("total").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Put, $"/admin/products/{Guid.NewGuid()}", mgr, Body("Z"))).StatusCode);
    }

    [Fact]
    public async Task The_warehouse_switches_availability_with_its_own_permission_only()
    {
        var mgr = await SignInAsync("catalog.manage");
        var wh = await SignInAsync("catalog.availability");
        var id = (await (await Send(HttpMethod.Post, "/admin/products", mgr, Body("W1"))).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Put, $"/admin/products/{id}/availability", mgr, new { value = "unavailable" })).StatusCode);
        var ok = await Send(HttpMethod.Put, $"/admin/products/{id}/availability", wh, new { value = "unavailable" });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.True((await ok.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("preOrder").GetBoolean());
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Put, $"/admin/products/{id}/availability", wh, new { value = "later" })).StatusCode);
        // a catalog edit never changes the override
        await Send(HttpMethod.Put, $"/admin/products/{id}", mgr, Body("W1", 70m));
        Assert.Equal("unavailable", (await (await Send(HttpMethod.Get, $"/catalog/products/{id}", wh)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("availabilityOverride").GetString());
    }

    [Fact]
    public async Task Inactive_products_are_hidden_from_users_and_visible_to_managers_on_request()
    {
        var mgr = await SignInAsync("catalog.manage");
        var user = await SignInAsync();
        var body = new { code = "OFF", lineId = _products.Lines.First(), nameEn = "Old", nameAr = "قديم", pharmacyPrice = 1m, publicPrice = 2m, active = false };
        var id = (await (await Send(HttpMethod.Post, "/admin/products", mgr, body)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        async Task<int> Count(string token, string q) => (await (await Send(HttpMethod.Get, "/catalog/products" + q, token)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("total").GetInt32();
        Assert.Equal(0, await Count(mgr, ""));
        Assert.Equal(1, await Count(mgr, "?includeInactive=true"));
        Assert.Equal(0, await Count(user, "?includeInactive=true"));
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"/catalog/products/{id}", user)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, $"/catalog/products/{id}", mgr)).StatusCode);
    }

    [Fact]
    public async Task A_switched_off_catalog_module_hides_every_endpoint()
    {
        var admin = await SignInAsync("catalog.manage", "catalog.availability");
        _config.Modules.Clear();
        _config.Modules.Add(new ModuleInfo("catalog", "Catalog", "الكتالوج", false, 1));
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, "/catalog/products", admin)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, "/admin/products", admin, Body())).StatusCode);
    }
}
