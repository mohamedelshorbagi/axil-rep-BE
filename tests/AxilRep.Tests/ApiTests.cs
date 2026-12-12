using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using AxilRep.Application.Auth;
using AxilRep.Application.Notifications;
using AxilRep.Application.Sms;
using AxilRep.Infrastructure.Sms;
using AxilRep.Infrastructure.Auth;
using AxilRep.Tests.Support;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AxilRep.Tests;

public class ApiFactory : WebApplicationFactory<Program>
{
    protected virtual int LoginLimit => 100;
    protected virtual bool ApiDocsEnabled => true;

    public FakeAuthStore Store { get; } = new();
    public FakeNotificationStore Notifications { get; } = new();
    public InMemorySmsMessageStore Sms { get; } = new();
    public InMemoryAdminStore Admin { get; }
    public InMemoryPricingStore Pricing { get; } = new();
    public InMemoryMasterDataStore Master { get; } = new();

    public ApiFactory() => Admin = new InMemoryAdminStore(Store);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        // UseSetting is read before Program.cs builds its services (ConfigureAppConfiguration is applied too late).
        builder.UseSetting("ConnectionStrings:Default", "Host=unused;Database=unused");
        builder.UseSetting("Auth:JwtKey", "test-key-test-key-test-key-test-key-1234");
        builder.UseSetting("Auth:LoginRateLimitPerMinute", LoginLimit.ToString());
        builder.UseSetting("Sms:RetryIntervalSeconds", "0");
        builder.UseSetting("OpenApi:Enabled", ApiDocsEnabled ? "true" : "false");
        builder.ConfigureServices(s =>
        {
            s.RemoveAll<IAuthStore>();
            s.AddSingleton<IAuthStore>(Store);
            s.RemoveAll<INotificationStore>();
            s.AddSingleton<INotificationStore>(Notifications);
            s.RemoveAll<ISmsMessageStore>();
            s.AddSingleton<ISmsMessageStore>(Sms);
            s.RemoveAll<AxilRep.Application.Admin.IAdminStore>();
            s.RemoveAll<AxilRep.Application.Admin.IAuditWriter>();
            s.AddSingleton<AxilRep.Application.Admin.IAdminStore>(Admin);
            s.AddSingleton<AxilRep.Application.Admin.IAuditWriter>(Admin);
            s.RemoveAll<AxilRep.Application.Pricing.IPricingStore>();
            s.AddSingleton<AxilRep.Application.Pricing.IPricingStore>(Pricing);
            s.RemoveAll<AxilRep.Application.MasterData.IMasterDataStore>();
            s.AddSingleton<AxilRep.Application.MasterData.IMasterDataStore>(Master);
        });
    }

    public UserAccount AddUser(string email, string password, string[] permissions, string[] scopes)
    {
        var u = new UserAccount(Guid.NewGuid(), "Test User", email, null, new IdentityPasswordHasher().Hash(password),
            false, true, "en", ["sales_manager"], permissions, scopes);
        Store.Users.Add(u);
        return u;
    }
}

public sealed class LimitedApiFactory : ApiFactory
{
    protected override int LoginLimit => 3;
}

public class ApiTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;
    private readonly HttpClient _client;

    public ApiTests(ApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
        factory.AddUser($"{Guid.NewGuid():N}@t.com", "x-unused-1", [], []);
    }

    private async Task<JsonElement> LoginAsync(string email, string password)
    {
        var r = await _client.PostAsJsonAsync("/auth/login", new { identifier = email, password });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return await r.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact]
    public async Task Health_is_open() =>
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/health")).StatusCode);

    [Fact]
    public async Task Live_is_open_and_ready_says_why_when_the_database_cannot_be_reached()
    {
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/health/live")).StatusCode);
        var ready = await _client.GetAsync("/health/ready");                 // the test factory points at a database that does not exist
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        Assert.Contains("database_unreachable", await ready.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task OpenApi_document_is_published()
    {
        var r = await _client.GetAsync("/openapi/v1.json");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Contains("/auth/login", await r.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Wrong_password_returns_401()
    {
        _factory.AddUser("a401@t.com", "Passw0rd!", [], []);
        var r = await _client.PostAsJsonAsync("/auth/login", new { identifier = "a401@t.com", password = "nope" });
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
    }

    [Fact]
    public async Task Protected_endpoint_without_a_token_returns_401() =>
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.GetAsync("/me")).StatusCode);

    [Fact]
    public async Task Garbage_token_returns_401()
    {
        var req = new HttpRequestMessage(HttpMethod.Get, "/me");
        req.Headers.Authorization = new("Bearer", "not-a-token");
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.SendAsync(req)).StatusCode);
    }

    [Fact]
    public async Task Login_then_me_returns_roles_permissions_and_scopes()
    {
        var district = Guid.NewGuid();
        _factory.AddUser("me@t.com", "Passw0rd!", ["orders.view"], [$"district:{district}"]);
        var tokens = await LoginAsync("me@t.com", "Passw0rd!");

        var req = new HttpRequestMessage(HttpMethod.Get, "/me");
        req.Headers.Authorization = new("Bearer", tokens.GetProperty("accessToken").GetString());
        var r = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var body = await r.Content.ReadAsStringAsync();
        Assert.Contains("orders.view", body);
        Assert.Contains($"district:{district}", body);
        Assert.Contains("sales_manager", body);
    }

    [Fact]
    public async Task Role_without_the_permission_is_forbidden_and_with_it_is_allowed()
    {
        _factory.AddUser("noperm@t.com", "Passw0rd!", ["orders.view"], ["global"]);
        _factory.AddUser("hasperm@t.com", "Passw0rd!", ["users.manage"], ["global"]);
        var authz = _factory.Services.GetRequiredService<IAuthorizationService>();

        async Task<bool> Can(string email)
        {
            var tokens = await LoginAsync(email, "Passw0rd!");
            var jwt = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler().ReadJwtToken(tokens.GetProperty("accessToken").GetString());
            var principal = new ClaimsPrincipal(new ClaimsIdentity(jwt.Claims, "test"));
            return (await authz.AuthorizeAsync(principal, "perm:users.manage")).Succeeded;
        }

        Assert.False(await Can("noperm@t.com"));
        Assert.True(await Can("hasperm@t.com"));
    }

    [Fact]
    public async Task Reset_request_returns_202_for_known_and_unknown_accounts()
    {
        _factory.AddUser("known@t.com", "Passw0rd!", [], []);
        Assert.Equal(HttpStatusCode.Accepted, (await _client.PostAsJsonAsync("/auth/password/reset-request", new { identifier = "known@t.com" })).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await _client.PostAsJsonAsync("/auth/password/reset-request", new { identifier = "ghost@t.com" })).StatusCode);
    }

    [Fact]
    public async Task Set_password_with_a_bad_link_returns_400()
    {
        var r = await _client.PostAsJsonAsync("/auth/password/set", new { token = "bogus", newPassword = "StrongPass1" });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [Fact]
    public async Task Login_is_rate_limited()
    {
        await using var limited = new LimitedApiFactory();
        var client = limited.CreateClient();
        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 5; i++)
            codes.Add((await client.PostAsJsonAsync("/auth/login", new { identifier = "x@t.com", password = "bad" })).StatusCode);

        Assert.Equal(3, codes.Count(c => c == HttpStatusCode.Unauthorized));
        Assert.Equal(2, codes.Count(c => c == HttpStatusCode.TooManyRequests));
    }
}
