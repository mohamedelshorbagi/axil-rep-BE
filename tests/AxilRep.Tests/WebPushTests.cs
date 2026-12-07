using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AxilRep.Application.Notifications;
using AxilRep.Infrastructure;
using AxilRep.Infrastructure.Notifications.WebPush;
using AxilRep.Tests.Support;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AxilRep.Tests;

public class WebPushTests
{
    // The example of RFC 8291, section 5 and appendix A.
    private const string RfcPlaintext = "V2hlbiBJIGdyb3cgdXAsIEkgd2FudCB0byBiZSBhIHdhdGVybWVsb24";
    private const string RfcAsPrivate = "yfWPiYE-n46HLnH0KqZOF1fJJU3MYrct3AELtAQ-oRw";
    private const string RfcAsPublic = "BP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A8";
    private const string RfcUaPublic = "BCVxsr7N_eNgVRqvHtD0zTZsEc6-VV-JvLexhqUzORcxaOzi6-AYWXvTBHm4bjyPjs7Vd8pZGH6SRpkNtoIAiw4";
    private const string RfcAuth = "BTBZMqHH6r4Tts7J_aSIgg";
    private const string RfcSalt = "DGv6ra1nlYgDCS1FRnbzlw";
    private const string RfcBody = "DGv6ra1nlYgDCS1FRnbzlwAAEABBBP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27ml" + "mlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A_yl95bQpu6cVPT" + "pK4Mqgkf1CXztLVBSt2Ks3oZwbuwXPXLWyouBWLVWGNWQexSgSxsj_Qulcy4a-fN";

    private static ECDiffieHellman AsKey()
    {
        var q = WebPushCrypto.FromBase64Url(RfcAsPublic);
        return ECDiffieHellman.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, D = WebPushCrypto.FromBase64Url(RfcAsPrivate), Q = new ECPoint { X = q[1..33], Y = q[33..65] } });
    }

    [Fact]
    public void Encryption_gives_exactly_the_body_of_the_RFC_8291_example()
    {
        using var key = AsKey();
        var body = WebPushCrypto.Encrypt(WebPushCrypto.FromBase64Url(RfcPlaintext), WebPushCrypto.FromBase64Url(RfcUaPublic), WebPushCrypto.FromBase64Url(RfcAuth), key, WebPushCrypto.FromBase64Url(RfcSalt));
        Assert.Equal(RfcBody, WebPushCrypto.ToBase64Url(body));
    }

    [Fact]
    public void A_normal_message_gets_a_fresh_key_and_salt_every_time_and_the_header_is_well_formed()
    {
        using var ua = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var uaPublic = WebPushCrypto.PublicPoint(ua.ExportParameters(false));
        var auth = RandomNumberGenerator.GetBytes(16);
        var one = WebPushCrypto.Encrypt("hello"u8, uaPublic, auth);
        var two = WebPushCrypto.Encrypt("hello"u8, uaPublic, auth);
        Assert.NotEqual(one, two);
        Assert.Equal(86 + 5 + 1 + 16, one.Length);                                   // header + text + the end marker + tag
        Assert.Equal([0, 0, 16, 0, 65], one[16..21]);                                // record size 4096, key id length 65
        Assert.Equal(4, one[21]);                                                    // uncompressed point
    }

    [Fact]
    public void Bad_keys_and_too_long_messages_are_refused()
    {
        var ok = WebPushCrypto.FromBase64Url(RfcUaPublic); var auth = WebPushCrypto.FromBase64Url(RfcAuth);
        Assert.Throws<ArgumentException>(() => WebPushCrypto.Encrypt("x"u8, ok[..64], auth));
        Assert.Throws<ArgumentException>(() => WebPushCrypto.Encrypt("x"u8, ok, auth[..8]));
        Assert.Throws<ArgumentException>(() => WebPushCrypto.Encrypt(new byte[WebPushCrypto.MaxPlaintext + 1], ok, auth));
        Assert.Equal(WebPushCrypto.HeaderLength + WebPushCrypto.MaxPlaintext + 1 + 16, WebPushCrypto.Encrypt(new byte[WebPushCrypto.MaxPlaintext], ok, auth).Length);   // exactly 4096
    }

    [Fact]
    public void A_vapid_token_is_signed_with_the_private_key_and_names_the_push_service()
    {
        var (pub, priv) = WebPushCrypto.GenerateVapidKeys();
        using var key = WebPushCrypto.LoadVapidKey(pub, priv);
        var expires = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var header = WebPushCrypto.VapidAuthorization(key, pub, "https://fcm.googleapis.com", "mailto:ops@c.example", expires);
        Assert.StartsWith("vapid t=", header);
        Assert.EndsWith($", k={pub}", header);
        var jwt = header["vapid t=".Length..header.IndexOf(", k=", StringComparison.Ordinal)].Split('.');
        Assert.Equal("""{"typ":"JWT","alg":"ES256"}""", Encoding.UTF8.GetString(WebPushCrypto.FromBase64Url(jwt[0])));
        var claims = JsonDocument.Parse(WebPushCrypto.FromBase64Url(jwt[1])).RootElement;
        Assert.Equal(("https://fcm.googleapis.com", "mailto:ops@c.example", expires.ToUnixTimeSeconds()), (claims.GetProperty("aud").GetString(), claims.GetProperty("sub").GetString(), claims.GetProperty("exp").GetInt64()));

        // anyone with the public key can check the signature (this is what the push service does)
        var q = WebPushCrypto.FromBase64Url(pub);
        using var verify = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = q[1..33], Y = q[33..65] } });
        Assert.Equal(64, WebPushCrypto.FromBase64Url(jwt[2]).Length);
        Assert.True(verify.VerifyData(Encoding.ASCII.GetBytes(jwt[0] + "." + jwt[1]), WebPushCrypto.FromBase64Url(jwt[2]), HashAlgorithmName.SHA256));
        Assert.False(verify.VerifyData(Encoding.ASCII.GetBytes(jwt[0] + "." + jwt[1] + "x"), WebPushCrypto.FromBase64Url(jwt[2]), HashAlgorithmName.SHA256));
    }

    [Fact]
    public void A_wrong_vapid_key_is_refused()
    {
        var (pub, priv) = WebPushCrypto.GenerateVapidKeys();
        Assert.Throws<InvalidOperationException>(() => WebPushCrypto.LoadVapidKey(pub[..40], priv));
        Assert.Throws<InvalidOperationException>(() => WebPushCrypto.LoadVapidKey(pub, priv[..20]));
    }

    // ---- the subscription -----------------------------------------------------------------------------------------------------------------------

    private static string Sub(string endpoint = "https://fcm.googleapis.com/fcm/send/abc", string? p256dh = null, string? auth = null) =>
        JsonSerializer.Serialize(new { endpoint, keys = new { p256dh = p256dh ?? RfcUaPublic, auth = auth ?? RfcAuth } });

    private static readonly string[] Allowed = new WebPushOptions().AllowedHosts;

    [Theory]
    [InlineData("https://fcm.googleapis.com/fcm/send/abc", true)]
    [InlineData("https://updates.push.services.mozilla.com/wpush/v2/xyz", true)]
    [InlineData("https://web.push.apple.com/Q123", true)]
    [InlineData("https://db5p.notify.windows.com/?token=1", true)]
    [InlineData("http://fcm.googleapis.com/fcm/send/abc", false)]            // not https
    [InlineData("https://127.0.0.1/hook", false)]                            // an address, not a push service
    [InlineData("https://internal.company.local/push", false)]               // a host we did not allow
    [InlineData("https://evilfcm.googleapis.com.attacker.com/x", false)]     // looks like the service but is not
    [InlineData("https://notfcm.googleapis.com.example.org", false)]
    [InlineData("https://user:pw@fcm.googleapis.com/x", false)]
    public void Only_https_addresses_of_allowed_push_services_are_accepted(string endpoint, bool ok)
    {
        Assert.Equal(ok, WebPushSubscription.TryParse(Sub(endpoint), Allowed, out var s, out var error));
        Assert.Equal(ok, s is not null && error is null);
    }

    [Fact]
    public void A_subscription_needs_valid_keys()
    {
        Assert.False(WebPushSubscription.TryParse(Sub(p256dh: "AAAA"), Allowed, out _, out _));
        Assert.False(WebPushSubscription.TryParse(Sub(auth: "AAAA"), Allowed, out _, out _));
        Assert.False(WebPushSubscription.TryParse("{\"endpoint\":\"https://fcm.googleapis.com/x\"}", Allowed, out _, out _));
        Assert.False(WebPushSubscription.TryParse("{not json", Allowed, out _, out var error));
        Assert.NotNull(error);
        Assert.False(WebPushSubscription.TryParse(Sub(p256dh: "!!!"), Allowed, out _, out _));
    }

    // ---- the sender -----------------------------------------------------------------------------------------------------------------------------

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(Uri Uri, string? Auth, string? Ttl, string[] Encoding, byte[] Body)> Calls { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Calls.Add((r.RequestUri!, r.Headers.TryGetValues("Authorization", out var a) ? a.Single() : null, r.Headers.TryGetValues("TTL", out var t) ? t.Single() : null,
                r.Content!.Headers.ContentEncoding.ToArray(), await r.Content.ReadAsByteArrayAsync(ct)));
            return respond(r);
        }
    }

    private static WebPushSender Sender(Handler h)
    {
        var (pub, priv) = WebPushCrypto.GenerateVapidKeys();
        return new WebPushSender(new HttpClient(h), new WebPushOptions { PublicKey = pub, PrivateKey = priv, Subject = "mailto:ops@c.example" }, new TestClock(new DateTimeOffset(2026, 12, 7, 0, 0, 0, TimeSpan.Zero)));
    }

    [Fact]
    public async Task A_message_is_encrypted_signed_and_posted_to_the_subscription_address()
    {
        var h = new Handler(_ => new HttpResponseMessage(HttpStatusCode.Created));
        var r = await Sender(h).SendAsync("web", Sub(), "New offer", "10% off");
        Assert.True(r.Success);
        var call = Assert.Single(h.Calls);
        Assert.Equal("https://fcm.googleapis.com/fcm/send/abc", call.Uri.ToString());
        Assert.StartsWith("vapid t=", call.Auth);
        Assert.Equal("86400", call.Ttl);
        Assert.Equal(["aes128gcm"], call.Encoding);
        Assert.True(call.Body.Length is > 86 and <= 4096);
        Assert.DoesNotContain("New offer", Encoding.UTF8.GetString(call.Body));        // it is not sent in the clear
        var jwt = call.Auth!["vapid t=".Length..call.Auth.IndexOf(", k=", StringComparison.Ordinal)].Split('.');
        Assert.Equal("https://fcm.googleapis.com", JsonDocument.Parse(WebPushCrypto.FromBase64Url(jwt[1])).RootElement.GetProperty("aud").GetString());
    }

    [Theory]
    [InlineData(HttpStatusCode.Gone, true)]
    [InlineData(HttpStatusCode.NotFound, true)]
    [InlineData(HttpStatusCode.TooManyRequests, false)]
    [InlineData(HttpStatusCode.InternalServerError, false)]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    public async Task A_gone_subscription_is_reported_as_invalid_and_other_failures_are_not(HttpStatusCode code, bool invalid)
    {
        var r = await Sender(new Handler(_ => new HttpResponseMessage(code))).SendAsync("web", Sub(), "t", "b");
        Assert.Equal((false, invalid), (r.Success, r.TokenInvalid));
        Assert.Contains(((int)code).ToString(), r.Error);
    }

    [Fact]
    public async Task A_stored_subscription_that_points_somewhere_not_allowed_is_never_called()
    {
        var h = new Handler(_ => new HttpResponseMessage(HttpStatusCode.Created));
        var r = await Sender(h).SendAsync("web", Sub("https://169.254.169.254/latest"), "t", "b");
        Assert.Equal((false, true), (r.Success, r.TokenInvalid));
        Assert.Empty(h.Calls);
    }

    [Fact]
    public async Task A_network_failure_is_a_failure_but_the_subscription_stays()
    {
        var r = await Sender(new Handler(_ => throw new HttpRequestException("down"))).SendAsync("web", Sub(), "t", "b");
        Assert.Equal((false, false), (r.Success, r.TokenInvalid));
    }

    [Fact]
    public async Task Browser_subscriptions_go_to_web_push_and_everything_else_to_the_main_provider()
    {
        var primary = new Recording("primary"); var web = new Recording("web");
        var router = new RoutingPushSender(primary, web);
        await router.SendAsync("web", Sub(), "t", "b");
        await router.SendAsync("web", "fcm-token-of-a-browser", "t", "b");
        await router.SendAsync("android", "tok", "t", "b");
        await router.SendAsync("android", Sub(), "t", "b");
        Assert.Equal(["web"], web.Sent);
        Assert.Equal(3, primary.Sent.Count);
    }

    private sealed class Recording(string name) : IPushSender
    {
        public List<string> Sent { get; } = [];
        public string ProviderName => name;
        public Task<PushResult> SendAsync(string platform, string token, string title, string body, CancellationToken ct = default) { Sent.Add(name); return Task.FromResult(new PushResult(true, null)); }
    }

    // ---- configuration --------------------------------------------------------------------------------------------------------------------------

    private static IServiceCollection Register(Dictionary<string, string?> extra)
    {
        var settings = new Dictionary<string, string?> { ["Auth:JwtKey"] = "test-key-test-key-test-key-test-key-1234", ["ConnectionStrings:Default"] = "Host=unused;Database=unused" };
        foreach (var e in extra) settings[e.Key] = e.Value;
        return new ServiceCollection().AddLogging().AddInfrastructure(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
    }

    [Fact]
    public void With_a_key_pair_configured_browsers_are_served_and_without_one_they_are_not()
    {
        var (pub, priv) = WebPushCrypto.GenerateVapidKeys();
        using var on = Register(new() { ["Push:WebPush:PublicKey"] = pub, ["Push:WebPush:PrivateKey"] = priv }).BuildServiceProvider();
        Assert.Equal("log+webpush", on.GetRequiredService<IPushSender>().ProviderName);
        using var off = Register([]).BuildServiceProvider();
        Assert.Equal("log", off.GetRequiredService<IPushSender>().ProviderName);
        Assert.False(off.GetRequiredService<WebPushOptions>().Enabled);
        Assert.Throws<InvalidOperationException>(() => Register(new() { ["Push:WebPush:PublicKey"] = pub, ["Push:WebPush:PrivateKey"] = "short" }));
    }

    // ---- the endpoints --------------------------------------------------------------------------------------------------------------------------

    private sealed class WebPushFactory(string? pub, string? priv) : ApiFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            if (pub is not null) { builder.UseSetting("Push:WebPush:PublicKey", pub); builder.UseSetting("Push:WebPush:PrivateKey", priv); }
        }
    }

    private static async Task<HttpResponseMessage> CallAsync(ApiFactory f, HttpClient c, HttpMethod m, string url, object? body = null)
    {
        var email = $"{Guid.NewGuid():N}@t.com";
        f.AddUser(email, "Passw0rd!x", [], []);
        var login = await (await c.PostAsJsonAsync("/auth/login", new { identifier = email, password = "Passw0rd!x" })).Content.ReadFromJsonAsync<JsonElement>();
        var r = new HttpRequestMessage(m, url) { Content = body is null ? null : JsonContent.Create(body) };
        r.Headers.Authorization = new("Bearer", login.GetProperty("accessToken").GetString());
        return await c.SendAsync(r);
    }

    [Fact]
    public async Task The_public_key_is_served_and_only_good_subscriptions_are_accepted_when_web_push_is_on()
    {
        var (pub, priv) = WebPushCrypto.GenerateVapidKeys();
        await using var f = new WebPushFactory(pub, priv); var c = f.CreateClient();
        var key = await (await CallAsync(f, c, HttpMethod.Get, "/devices/web-push/public-key")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(pub, key.GetProperty("publicKey").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await CallAsync(f, c, HttpMethod.Put, "/devices", new { platform = "web", token = Sub() })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await CallAsync(f, c, HttpMethod.Put, "/devices", new { platform = "web", token = Sub("https://169.254.169.254/x") })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await CallAsync(f, c, HttpMethod.Put, "/devices", new { platform = "web", token = Sub(p256dh: "AAAA") })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await CallAsync(f, c, HttpMethod.Put, "/devices", new { platform = "web", token = "plain-fcm-browser-token" })).StatusCode);
    }

    [Fact]
    public async Task Without_keys_there_is_no_public_key_and_browser_subscriptions_are_refused_but_other_tokens_still_work()
    {
        await using var f = new WebPushFactory(null, null); var c = f.CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await CallAsync(f, c, HttpMethod.Get, "/devices/web-push/public-key")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await CallAsync(f, c, HttpMethod.Put, "/devices", new { platform = "web", token = Sub() })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await CallAsync(f, c, HttpMethod.Put, "/devices", new { platform = "android", token = "abc" })).StatusCode);
    }
}
