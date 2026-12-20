using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AxilRep.Application.Admin;
using AxilRep.Application.Config;
using AxilRep.Application.Providers;
using AxilRep.Infrastructure.Maps;
using AxilRep.Infrastructure.Secrets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AxilRep.Tests;

internal sealed class MapsHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    public List<string> Urls { get; } = [];
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Urls.Add(request.RequestUri!.OriginalString);
        return Task.FromResult(respond(request));
    }
    public static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}

internal sealed class FakeKeyTester : IMapsKeyTester
{
    public List<(string Provider, string Key)> Calls { get; } = [];
    public ProviderTestResult Answer { get; set; } = new(true, "OK", "fine");
    public Task<ProviderTestResult> TestAsync(string provider, string apiKey, CancellationToken ct = default)
    {
        Calls.Add((provider, apiKey));
        return Task.FromResult(Answer);
    }
}

public class SecretProtectorTests
{
    internal static string NewMasterKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    [Fact]
    public void A_value_round_trips_only_under_the_same_master_key_and_purpose()
    {
        var p = AesGcmSecretProtector.FromConfig(NewMasterKey());
        var sealedValue = p.Protect("AIzaSyExampleExampleExample1234", "maps.api_key");
        Assert.StartsWith("v1:", sealedValue);
        Assert.DoesNotContain("AIza", sealedValue);
        Assert.NotEqual(sealedValue, p.Protect("AIzaSyExampleExampleExample1234", "maps.api_key"));   // a fresh nonce every time
        Assert.Equal("AIzaSyExampleExampleExample1234", p.Unprotect(sealedValue, "maps.api_key"));
        Assert.Null(p.Unprotect(sealedValue, "sms.api_key"));                                       // bound to the setting it was made for
        Assert.Null(AesGcmSecretProtector.FromConfig(NewMasterKey()).Unprotect(sealedValue, "maps.api_key"));
        var bytes = Convert.FromBase64String(sealedValue[3..]); bytes[^1] ^= 1;
        Assert.Null(p.Unprotect("v1:" + Convert.ToBase64String(bytes), "maps.api_key"));             // tampered
        Assert.Null(p.Unprotect("plain-text", "maps.api_key"));
        Assert.Null(p.Unprotect("v1:not base64!", "maps.api_key"));
    }

    [Fact]
    public void Without_a_master_key_nothing_is_protected_and_a_bad_master_key_stops_startup()
    {
        var none = AesGcmSecretProtector.FromConfig(null);
        Assert.False(none.Available);
        Assert.Throws<InvalidOperationException>(() => none.Protect("x", "maps.api_key"));
        Assert.Null(none.Unprotect("v1:AAAA", "maps.api_key"));
        Assert.Throws<InvalidOperationException>(() => AesGcmSecretProtector.FromConfig("not base64"));
        Assert.Throws<InvalidOperationException>(() => AesGcmSecretProtector.FromConfig(Convert.ToBase64String(new byte[16])));
    }
}

public class MapsProviderServiceTests
{
    private const string Key = "AIzaSyTestKeyTestKeyTestKey9876";
    private readonly FakeConfigStore _store = new();
    private readonly FakeKeyTester _tester = new();
    private readonly AesGcmSecretProtector _secrets = AesGcmSecretProtector.FromConfig(SecretProtectorTests.NewMasterKey());
    private readonly Guid _admin = Guid.NewGuid();

    private MapsProviderService Svc(MapsDefaults? defaults = null, ISecretProtector? secrets = null) =>
        new(_store, secrets ?? _secrets, defaults ?? new MapsDefaults("none", null), _tester);

    [Fact]
    public async Task Without_company_settings_the_configuration_applies()
    {
        var e = await Svc(new MapsDefaults("google", "config-key-config-key-config-key")).EffectiveAsync();
        Assert.Equal(("google", "config-key-config-key-config-key", "configuration"), (e.Provider, e.ApiKey, e.Source));
        var v = await Svc(new MapsDefaults("google", "config-key-config-key-config-key")).GetAsync();
        Assert.True(v.KeySet); Assert.Equal("****-key", v.KeyHint); Assert.Equal("configuration", v.Source);
    }

    [Fact]
    public async Task Setting_google_stores_the_key_encrypted_returns_only_a_hint_and_applies_at_once()
    {
        var svc = Svc();
        var r = await svc.SetAsync(new("Google", $"  {Key} "), _admin, "1.2.3.4");
        Assert.True(r.Succeeded);
        Assert.Equal(("google", true, "****9876", "settings"), (r.Value!.Provider, r.Value.KeySet, r.Value.KeyHint, r.Value.Source));
        Assert.DoesNotContain(Key, JsonSerializer.Serialize(r.Value));

        Assert.Equal("\"google\"", _store.Settings[MapsProviderService.ProviderKey]);
        Assert.DoesNotContain(Key, _store.Settings[MapsProviderService.ApiKeyKey]);
        Assert.StartsWith("\"v1:", _store.Settings[MapsProviderService.ApiKeyKey]);

        var e = await svc.EffectiveAsync();
        Assert.Equal(("google", Key, "settings"), (e.Provider, e.ApiKey, e.Source));   // the next plan uses it, no restart
    }

    [Fact]
    public async Task The_audit_row_records_the_change_without_the_key()
    {
        await Svc().SetAsync(new("google", Key), _admin, "1.2.3.4");
        var a = Assert.Single(_store.Audits);
        Assert.Equal(("provider.maps.update", "company_setting", "maps", (Guid?)_admin, "1.2.3.4"), (a.Action, a.EntityType, a.EntityId, a.ActorUserId, a.Ip));
        Assert.DoesNotContain(Key, a.AfterJson);
        Assert.DoesNotContain("v1:", a.AfterJson);
        Assert.Contains("\"keyChanged\":true", a.AfterJson);
        Assert.Contains("****9876", a.AfterJson);
    }

    [Fact]
    public async Task No_key_keeps_the_saved_one_and_an_empty_key_removes_it()
    {
        var svc = Svc();
        await svc.SetAsync(new("google", Key), _admin, null);
        Assert.True((await svc.SetAsync(new("google", null), _admin, null)).Succeeded);
        Assert.Equal(Key, (await svc.EffectiveAsync()).ApiKey);

        Assert.Equal(AdminError.Invalid, (await svc.SetAsync(new("google", ""), _admin, null)).Error);   // google cannot lose its key
        var off = await svc.SetAsync(new("none", ""), _admin, null);
        Assert.Equal(("none", false), (off.Value!.Provider, off.Value.KeySet));
        Assert.Equal("null", _store.Settings[MapsProviderService.ApiKeyKey]);
        Assert.Equal(AdminError.Invalid, (await svc.SetAsync(new("google", null), _admin, null)).Error);
    }

    [Fact]
    public async Task Turning_the_provider_off_keeps_the_key_for_later()
    {
        var svc = Svc();
        await svc.SetAsync(new("google", Key), _admin, null);
        await svc.SetAsync(new("none", null), _admin, null);
        Assert.Equal("none", (await svc.EffectiveAsync()).Provider);
        Assert.True((await svc.SetAsync(new("google", null), _admin, null)).Succeeded);
        Assert.Equal(Key, (await svc.EffectiveAsync()).ApiKey);
    }

    [Theory]
    [InlineData(null, Key)]
    [InlineData("mapbox", Key)]
    [InlineData("google", "short")]
    [InlineData("google", "AIzaSy has spaces in the key 123")]
    public async Task Bad_input_is_refused_and_nothing_is_saved(string? provider, string key)
    {
        Assert.Equal(AdminError.Invalid, (await Svc().SetAsync(new(provider, key), _admin, null)).Error);
        Assert.Empty(_store.Settings); Assert.Empty(_store.Audits);
    }

    [Fact]
    public async Task Without_a_master_key_a_key_cannot_be_saved_but_the_provider_can_be_switched_off()
    {
        var svc = Svc(secrets: AesGcmSecretProtector.FromConfig(null));
        var r = await svc.SetAsync(new("google", Key), _admin, null);
        Assert.Equal(AdminError.Invalid, r.Error); Assert.Contains("Secrets:Key", r.Message);
        Assert.True((await svc.SetAsync(new("none", null), _admin, null)).Succeeded);
        var v = await svc.GetAsync();
        Assert.False(v.CanStoreKeys); Assert.NotNull(v.Warning);
    }

    [Fact]
    public async Task A_key_saved_under_another_master_key_is_reported_and_not_used()
    {
        await Svc().SetAsync(new("google", Key), _admin, null);
        var other = Svc(secrets: AesGcmSecretProtector.FromConfig(SecretProtectorTests.NewMasterKey()));
        var v = await other.GetAsync();
        Assert.True(v.KeySet); Assert.Null(v.KeyHint); Assert.Contains("cannot be read", v.Warning);
        Assert.Null((await other.EffectiveAsync()).ApiKey);
        Assert.Equal(AdminError.Invalid, (await other.SetAsync(new("google", null), _admin, null)).Error);
        Assert.True((await other.SetAsync(new("google", Key), _admin, null)).Succeeded);   // saving it again fixes it
    }

    [Fact]
    public async Task The_test_uses_the_sent_key_or_the_saved_one_and_never_echoes_it()
    {
        var svc = Svc();
        Assert.Equal("NO_PROVIDER", (await svc.TestAsync(null)).Value!.Status);
        Assert.Equal("NO_KEY", (await svc.TestAsync(new("google", null))).Value!.Status);
        Assert.Empty(_tester.Calls);

        _tester.Answer = new(false, "REQUEST_DENIED", $"The provided API key {Key} is invalid.");
        var r = await svc.TestAsync(new("google", Key));
        Assert.Equal(("google", Key), Assert.Single(_tester.Calls));
        Assert.False(r.Value!.Ok); Assert.DoesNotContain(Key, r.Value.Message);

        await svc.SetAsync(new("google", Key), _admin, null);
        _tester.Answer = new(true, "OK", "fine");
        Assert.True((await svc.TestAsync(null)).Value!.Ok);
        Assert.Equal(Key, _tester.Calls[^1].Key);
        Assert.Empty(_store.Settings.Keys.Where(k => k.StartsWith("maps.test")));
    }

    [Fact]
    public async Task The_road_distance_provider_follows_the_settings_on_every_call()
    {
        var h = new MapsHandler(_ => MapsHandler.Json("{\"status\":\"OK\",\"rows\":[{\"elements\":[{\"status\":\"OK\",\"distance\":{\"value\":10}},{\"status\":\"OK\",\"distance\":{\"value\":900}}]},{\"elements\":[{\"status\":\"OK\",\"distance\":{\"value\":900}},{\"status\":\"OK\",\"distance\":{\"value\":10}}]}]}"));
        var svc = Svc();
        var roads = new CompanyRoadDistanceProvider(svc, new MapsHttp(new HttpClient(h)));
        Assert.Null(await roads.GetMatrixAsync([(30.0, 31.0), (30.1, 31.0)]));
        Assert.Empty(h.Urls);

        await svc.SetAsync(new("google", Key), _admin, null);
        var m = await roads.GetMatrixAsync([(30.0, 31.0), (30.1, 31.0)]);
        Assert.Equal("google", m!.Source);
        Assert.Contains($"key={Key}", Assert.Single(h.Urls));

        await svc.SetAsync(new("none", null), _admin, null);
        Assert.Null(await roads.GetMatrixAsync([(30.0, 31.0), (30.1, 31.0)]));
        Assert.Single(h.Urls);
    }

    [Fact]
    public async Task The_google_key_check_reads_googles_answer()
    {
        var ok = new MapsKeyTester(new MapsHttp(new HttpClient(new MapsHandler(_ => MapsHandler.Json("{\"status\":\"OK\",\"rows\":[]}")))));
        Assert.True((await ok.TestAsync("google", Key)).Ok);
        var denied = new MapsKeyTester(new MapsHttp(new HttpClient(new MapsHandler(_ => MapsHandler.Json("{\"status\":\"REQUEST_DENIED\",\"error_message\":\"The provided API key is invalid.\"}")))));
        var r = await denied.TestAsync("google", Key);
        Assert.Equal((false, "REQUEST_DENIED", "The provided API key is invalid."), (r.Ok, r.Status, r.Message));
        var down = new MapsKeyTester(new MapsHttp(new HttpClient(new MapsHandler(_ => new HttpResponseMessage(HttpStatusCode.BadGateway)))));
        Assert.Equal("HTTP_502", (await down.TestAsync("google", Key)).Status);
    }
}

public class MapsProviderApiTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private const string Key = "AIzaSyApiKeyApiKeyApiKeyApi4321";
    private readonly FakeConfigStore _config = new();
    private readonly MapsHandler _google = new(_ => MapsHandler.Json("{\"status\":\"OK\",\"rows\":[]}"));

    private HttpClient Client() => factory.WithWebHostBuilder(b => b.ConfigureServices(s =>
    {
        s.RemoveAll<ICompanyConfigStore>(); s.AddSingleton<ICompanyConfigStore>(_config);
        s.RemoveAll<ISecretProtector>(); s.AddSingleton<ISecretProtector>(AesGcmSecretProtector.FromConfig(SecretProtectorTests.NewMasterKey()));
        s.RemoveAll<MapsHttp>(); s.AddSingleton(new MapsHttp(new HttpClient(_google)));
    })).CreateClient();

    private async Task<string> SignInAsync(HttpClient c, params string[] permissions)
    {
        var email = $"{Guid.NewGuid():N}@t.com";
        factory.AddUser(email, "Passw0rd!x", permissions, []);
        var r = await c.PostAsJsonAsync("/auth/login", new { identifier = email, password = "Passw0rd!x" });
        return (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString()!;
    }

    private static HttpRequestMessage Req(HttpMethod m, string url, string token, object? body = null)
    {
        var r = new HttpRequestMessage(m, url) { Content = body is null ? null : JsonContent.Create(body) };
        r.Headers.Authorization = new("Bearer", token);
        return r;
    }

    [Fact]
    public async Task The_provider_routes_need_sign_in_and_modules_manage()
    {
        var c = Client();
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/admin/providers/maps")).StatusCode);
        var nobody = await SignInAsync(c, "users.manage");
        Assert.Equal(HttpStatusCode.Forbidden, (await c.SendAsync(Req(HttpMethod.Get, "/admin/providers/maps", nobody))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await c.SendAsync(Req(HttpMethod.Put, "/admin/providers/maps", nobody, new { provider = "google", apiKey = Key }))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await c.SendAsync(Req(HttpMethod.Post, "/admin/providers/maps/test", nobody))).StatusCode);
        Assert.Empty(_config.Settings);
    }

    [Fact]
    public async Task An_admin_sets_the_key_tests_it_and_reads_back_only_a_hint()
    {
        var c = Client();
        var token = await SignInAsync(c, "modules.manage");

        var start = await (await c.SendAsync(Req(HttpMethod.Get, "/admin/providers/maps", token))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("none", start.GetProperty("provider").GetString());
        Assert.True(start.GetProperty("canStoreKeys").GetBoolean());

        Assert.Equal(HttpStatusCode.BadRequest, (await c.SendAsync(Req(HttpMethod.Put, "/admin/providers/maps", token, new { provider = "mapbox" }))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.SendAsync(Req(HttpMethod.Put, "/admin/providers/maps", token, new { provider = "google" }))).StatusCode);

        var put = await c.SendAsync(Req(HttpMethod.Put, "/admin/providers/maps", token, new { provider = "google", apiKey = Key }));
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        var putBody = await put.Content.ReadAsStringAsync();
        Assert.DoesNotContain(Key, putBody);
        Assert.Contains("****4321", putBody);

        var get = await (await c.SendAsync(Req(HttpMethod.Get, "/admin/providers/maps", token))).Content.ReadAsStringAsync();
        Assert.DoesNotContain(Key, get);
        Assert.Contains("\"source\":\"settings\"", get);

        var test = await c.SendAsync(Req(HttpMethod.Post, "/admin/providers/maps/test", token));
        Assert.Equal(HttpStatusCode.OK, test.StatusCode);
        Assert.True((await test.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("ok").GetBoolean());
        Assert.Contains($"key={Key}", Assert.Single(_google.Urls));   // the saved key went to Google, nowhere else
    }
}
