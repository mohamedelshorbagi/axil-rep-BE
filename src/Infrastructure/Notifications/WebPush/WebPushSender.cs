using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AxilRep.Application.Notifications;

namespace AxilRep.Infrastructure.Notifications.WebPush;

/// <summary>Per-company web push settings ("Push:WebPush"): the VAPID key pair (made with <c>--generate-vapid-keys</c>) and a contact address for the push services.</summary>
public sealed class WebPushOptions
{
    public const string SectionName = "Push:WebPush";
    public string? PublicKey { get; set; }
    public string? PrivateKey { get; set; }
    /// <summary>A mailto: or https: contact the push services can use, e.g. mailto:ops@company.example.</summary>
    public string Subject { get; set; } = "mailto:admin@localhost";
    /// <summary>Push services we are willing to call (a host or any of its subdomains). The subscription's address comes from the browser, so it is checked before anything is sent to it.</summary>
    public string[] AllowedHosts { get; set; } = ["fcm.googleapis.com", "push.services.mozilla.com", "push.apple.com", "notify.windows.com"];
    public bool Enabled => !string.IsNullOrWhiteSpace(PublicKey) && !string.IsNullOrWhiteSpace(PrivateKey);
}

/// <summary>What a browser gives when a person allows notifications: where to send, and the two values used to encrypt for it.</summary>
public sealed record WebPushSubscription(string Endpoint, byte[] P256dh, byte[] Auth)
{
    public static bool LooksLikeSubscription(string token) => token.TrimStart().StartsWith('{');

    public static bool TryParse(string json, IReadOnlyCollection<string> allowedHosts, out WebPushSubscription? subscription, out string? error)
    {
        subscription = null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var endpoint = root.TryGetProperty("endpoint", out var e) ? e.GetString() : null;
            if (!root.TryGetProperty("keys", out var keys) || keys.ValueKind != JsonValueKind.Object) { error = "The subscription has no keys."; return false; }
            var p256dh = keys.TryGetProperty("p256dh", out var k) ? k.GetString() : null;
            var auth = keys.TryGetProperty("auth", out var a) ? a.GetString() : null;
            if (endpoint is null || p256dh is null || auth is null) { error = "The subscription needs an endpoint and the p256dh and auth keys."; return false; }
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || endpoint.Length > 2000 || !string.IsNullOrEmpty(uri.UserInfo))
            { error = "The subscription address must be a plain https address."; return false; }
            if (IPAddress.TryParse(uri.Host.Trim('[', ']'), out _) || !allowedHosts.Any(h => uri.Host.Equals(h, StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith("." + h, StringComparison.OrdinalIgnoreCase)))
            { error = "The subscription points to a push service that is not allowed."; return false; }
            var key = WebPushCrypto.FromBase64Url(p256dh); var secret = WebPushCrypto.FromBase64Url(auth);
            if (key.Length != 65 || key[0] != 4 || secret.Length != 16) { error = "The subscription keys are not valid."; return false; }
            subscription = new WebPushSubscription(endpoint, key, secret); error = null; return true;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or ArgumentException)
        {
            error = "The subscription is not valid."; return false;
        }
    }
}

/// <summary>Sends to browsers directly through their push service (Web Push with VAPID). The device token of a web subscription is the subscription's JSON.</summary>
public sealed class WebPushSender : IPushSender, IDisposable
{
    private readonly HttpClient _http;
    private readonly WebPushOptions _options;
    private readonly TimeProvider _clock;
    private readonly ECDsa _key;

    public WebPushSender(HttpClient http, WebPushOptions options, TimeProvider clock)
    {
        _http = http; _options = options; _clock = clock;
        _key = WebPushCrypto.LoadVapidKey(options.PublicKey!, options.PrivateKey!);
    }

    public string ProviderName => "webpush";

    public async Task<PushResult> SendAsync(string platform, string token, string title, string body, CancellationToken ct = default)
    {
        if (!WebPushSubscription.TryParse(token, _options.AllowedHosts, out var sub, out var why))
            return new PushResult(false, why, TokenInvalid: true);
        try
        {
            var payload = JsonSerializer.SerializeToUtf8Bytes(new { title = Cut(title, 200), body = Cut(body, 1000) });
            var uri = new Uri(sub!.Endpoint);
            using var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = new ByteArrayContent(WebPushCrypto.Encrypt(payload, sub.P256dh, sub.Auth)) };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            request.Content.Headers.ContentEncoding.Add("aes128gcm");
            request.Headers.TryAddWithoutValidation("Authorization", WebPushCrypto.VapidAuthorization(_key, _options.PublicKey!, uri.GetLeftPart(UriPartial.Authority), _options.Subject, _clock.GetUtcNow().AddHours(12)));
            request.Headers.TryAddWithoutValidation("TTL", "86400");
            request.Headers.TryAddWithoutValidation("Urgency", "normal");
            using var response = await _http.SendAsync(request, ct);
            if (response.IsSuccessStatusCode) return new PushResult(true, null);
            // 404 and 410: the person turned notifications off or the subscription expired
            var gone = response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone;
            return new PushResult(false, $"Push service answered {(int)response.StatusCode}", gone);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new PushResult(false, ex.Message);
        }
    }

    private static string Cut(string s, int max) => s.Length <= max ? s : s[..max];

    public void Dispose() => _key.Dispose();
}

/// <summary>Browser subscriptions go to the web push sender, everything else to the configured provider (log or FCM).</summary>
public sealed class RoutingPushSender(IPushSender primary, IPushSender web) : IPushSender
{
    public string ProviderName => $"{primary.ProviderName}+{web.ProviderName}";

    public Task<PushResult> SendAsync(string platform, string token, string title, string body, CancellationToken ct = default) =>
        platform == "web" && WebPushSubscription.LooksLikeSubscription(token)
            ? web.SendAsync(platform, token, title, body, ct)
            : primary.SendAsync(platform, token, title, body, ct);
}
