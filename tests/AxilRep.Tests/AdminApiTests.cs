using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AxilRep.Api.Admin;
using AxilRep.Application.Config;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AxilRep.Tests;

public class AdminApiTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private readonly FakeConfigStore _config = new();
    private HttpClient Client() => factory.WithWebHostBuilder(b => b.ConfigureServices(s =>
    {
        s.RemoveAll<ICompanyConfigStore>();
        s.AddSingleton<ICompanyConfigStore>(_config);
    })).CreateClient();

    private async Task<(Guid Id, string Token)> SignInAsync(HttpClient c, params string[] permissions)
    {
        var email = $"{Guid.NewGuid():N}@t.com";
        var user = factory.AddUser(email, "Passw0rd!x", permissions, []);
        var r = await c.PostAsJsonAsync("/auth/login", new { identifier = email, password = "Passw0rd!x" });
        return (user.Id, (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString()!);
    }

    private static HttpRequestMessage Req(HttpMethod m, string url, string token, object? body = null)
    {
        var r = new HttpRequestMessage(m, url) { Content = body is null ? null : JsonContent.Create(body) };
        r.Headers.Authorization = new("Bearer", token);
        return r;
    }

    [Fact]
    public async Task Admin_endpoints_need_sign_in_and_the_matching_permission()
    {
        var c = Client();
        foreach (var url in new[] { "/admin/users", "/admin/roles", "/admin/permissions", "/admin/modules", "/admin/audit" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync(url)).StatusCode);

        var (_, nobody) = await SignInAsync(c);
        foreach (var url in new[] { "/admin/users", "/admin/roles", "/admin/modules", "/admin/audit" })
            Assert.Equal(HttpStatusCode.Forbidden, (await c.SendAsync(Req(HttpMethod.Get, url, nobody))).StatusCode);

        // one permission opens only its own area
        var (_, usersOnly) = await SignInAsync(c, "users.manage");
        Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(Req(HttpMethod.Get, "/admin/users", usersOnly))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await c.SendAsync(Req(HttpMethod.Get, "/admin/roles", usersOnly))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await c.SendAsync(Req(HttpMethod.Get, "/admin/audit", usersOnly))).StatusCode);
    }

    [Fact]
    public async Task Create_user_then_conflict_update_deactivate_and_read_the_audit_trail()
    {
        var c = Client();
        var (adminId, token) = await SignInAsync(c, "users.manage", "audit.view");
        factory.Admin.Users.Add(new(adminId, "Admin", "admin@x.com", null, "en", true, false, null, null, ["admin"], []));
        var email = $"{Guid.NewGuid():N}@x.com";

        var created = await c.SendAsync(Req(HttpMethod.Post, "/admin/users", token,
            new { fullName = "New Rep", email, phone = "+2010" + Random.Shared.Next(10000000, 99999999), roleCodes = new[] { "sales_rep" } }));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var body = await created.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(body.GetProperty("passwordLinkSent").GetBoolean());
        var id = body.GetProperty("user").GetProperty("id").GetGuid();

        var dup = await c.SendAsync(Req(HttpMethod.Post, "/admin/users", token, new { fullName = "Dup", email, roleCodes = Array.Empty<string>() }));
        Assert.Equal(HttpStatusCode.Conflict, dup.StatusCode);
        var bad = await c.SendAsync(Req(HttpMethod.Post, "/admin/users", token, new { fullName = "", email = "x@y.com" }));
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.SendAsync(Req(HttpMethod.Get, $"/admin/users/{Guid.NewGuid()}", token))).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(Req(HttpMethod.Put, $"/admin/users/{id}/scopes", token, new { scopes = new[] { new { type = "global", @ref = (Guid?)null } } }))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(Req(HttpMethod.Put, $"/admin/users/{id}/active", token, new { enabled = false }))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.SendAsync(Req(HttpMethod.Put, $"/admin/users/{adminId}/active", token, new { enabled = false }))).StatusCode);

        var list = await (await c.SendAsync(Req(HttpMethod.Get, "/admin/users?active=false", token))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains(list.GetProperty("items").EnumerateArray(), u => u.GetProperty("id").GetGuid() == id);

        var audit = await (await c.SendAsync(Req(HttpMethod.Get, "/admin/audit?entityType=user", token))).Content.ReadFromJsonAsync<JsonElement>();
        var actions = audit.GetProperty("items").EnumerateArray().Select(a => a.GetProperty("action").GetString()).ToList();
        Assert.Contains("user.create", actions);
        Assert.Contains("user.deactivate", actions);
    }

    [Fact]
    public async Task Roles_and_permissions_are_listed_and_role_permissions_can_be_changed()
    {
        var c = Client();
        var (_, token) = await SignInAsync(c, "roles.manage");
        var roles = await (await c.SendAsync(Req(HttpMethod.Get, "/admin/roles", token))).Content.ReadFromJsonAsync<JsonElement>();
        var rep = roles.EnumerateArray().First(r => r.GetProperty("code").GetString() == "sales_rep").GetProperty("id").GetGuid();
        var perms = await (await c.SendAsync(Req(HttpMethod.Get, "/admin/permissions", token))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(perms.GetArrayLength() > 0);

        var put = await c.SendAsync(Req(HttpMethod.Put, $"/admin/roles/{rep}/permissions", token, new { codes = new[] { "orders.place" } }));
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        Assert.Equal("orders.place", (await put.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("permissions")[0].GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await c.SendAsync(Req(HttpMethod.Put, $"/admin/roles/{rep}/permissions", token, new { codes = new[] { "bad.code" } }))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.SendAsync(Req(HttpMethod.Put, $"/admin/roles/{Guid.NewGuid()}/permissions", token, new { codes = Array.Empty<string>() }))).StatusCode);
    }

    [Fact]
    public async Task Modules_can_be_toggled_with_an_audit_record_and_unknown_codes_are_404()
    {
        _config.Modules.Add(new("orders", "Orders", "الطلبات", true, 1));
        var c = Client();
        var (_, token) = await SignInAsync(c, "modules.manage");

        Assert.Equal(HttpStatusCode.NoContent, (await c.SendAsync(Req(HttpMethod.Put, "/admin/modules/orders", token, new { enabled = false }))).StatusCode);
        Assert.False(_config.Modules[0].Enabled);
        var audit = Assert.Single(_config.Audits);
        Assert.Equal("module.toggle", audit.Action);
        Assert.Equal("orders", audit.EntityId);
        Assert.Contains("true", audit.BeforeJson);
        Assert.Contains("false", audit.AfterJson);
        Assert.Equal(HttpStatusCode.NotFound, (await c.SendAsync(Req(HttpMethod.Put, "/admin/modules/ghost", token, new { enabled = true }))).StatusCode);

        var list = await (await c.SendAsync(Req(HttpMethod.Get, "/admin/modules", token))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, list.GetArrayLength());
    }

    [Fact]
    public async Task A_module_counts_as_available_only_when_it_exists_and_is_switched_on()
    {
        var store = new FakeConfigStore();
        store.Modules.Add(new("orders", "Orders", "الطلبات", true, 1));
        store.Modules.Add(new("marketing", "Marketing", "التسويق", false, 2));
        var http = new DefaultHttpContext { RequestServices = new ServiceCollection().AddSingleton<ICompanyConfigStore>(store).BuildServiceProvider() };

        Assert.True(await RequireModuleFilter.IsEnabledAsync(http, "orders"));
        Assert.False(await RequireModuleFilter.IsEnabledAsync(http, "marketing"));
        Assert.False(await RequireModuleFilter.IsEnabledAsync(http, "nothing"));
    }
}
