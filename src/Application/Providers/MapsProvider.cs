using System.Text.Json;
using AxilRep.Application.Admin;
using AxilRep.Application.Config;

namespace AxilRep.Application.Providers;

/// <summary>
/// Encrypts provider credentials before they are stored in company settings. Not <see cref="Available"/> when the server has no master key
/// (setting <c>Secrets:Key</c>); credentials cannot be saved then. <paramref name="purpose"/> binds a value to the setting it was made for.
/// </summary>
public interface ISecretProtector
{
    bool Available { get; }
    string Protect(string plain, string purpose);
    /// <summary>Null when the value cannot be read (other master key, tampered, not a protected value).</summary>
    string? Unprotect(string protectedValue, string purpose);
}

/// <summary>The maps provider from configuration (<c>Maps:Provider</c>, <c>Maps:ApiKey</c>), used while company settings have none.</summary>
public sealed record MapsDefaults(string Provider, string? ApiKey);

/// <summary>The maps provider in effect. Source is "settings" (company settings) or "configuration".</summary>
public sealed record MapsSettings(string Provider, string? ApiKey, string Source);

/// <summary>What the admin screen shows. The key itself is never returned: only whether one is set and its last four characters.</summary>
public sealed record MapsProviderView(string Provider, bool KeySet, string? KeyHint, string Source, bool CanStoreKeys, string? Warning);

/// <summary>Provider "none" or "google". ApiKey: null keeps the saved key, "" removes it, anything else replaces it.</summary>
public sealed record MapsProviderInput(string? Provider, string? ApiKey);

public sealed record ProviderTestResult(bool Ok, string Status, string? Message);

/// <summary>Checks a key against the provider with one small request. Nothing is saved.</summary>
public interface IMapsKeyTester
{
    Task<ProviderTestResult> TestAsync(string provider, string apiKey, CancellationToken ct = default);
}

/// <summary>
/// The company's maps provider (road distances for weekly plans), set up by an admin and stored in company settings: <c>maps.provider</c> and the
/// encrypted <c>maps.api_key</c>. While <c>maps.provider</c> is not in the settings, configuration applies. The key never leaves the server and is not
/// written to the audit log.
/// </summary>
public sealed class MapsProviderService(ICompanyConfigStore store, ISecretProtector secrets, MapsDefaults defaults, IMapsKeyTester tester)
{
    public const string ProviderKey = "maps.provider", ApiKeyKey = "maps.api_key";
    public static readonly string[] Providers = ["none", "google"];
    public const int MinKeyLength = 20, MaxKeyLength = 200;

    private static AdminResult<T> Fail<T>(string m) => AdminResult<T>.Fail(AdminError.Invalid, m);
    private static string JsonOf(object? o) => JsonSerializer.Serialize(o, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private sealed record Stored(string? Provider, string? RawKey, string? Key, bool KeyUnreadable);

    private async Task<Stored> ReadAsync(CancellationToken ct)
    {
        var s = await store.GetSettingsAsync(["maps."], ct);
        var provider = Str(s, ProviderKey);
        var raw = Str(s, ApiKeyKey);
        var key = raw is null ? null : secrets.Unprotect(raw, ApiKeyKey);
        return new(provider, raw, key, raw is not null && key is null);
    }

    /// <summary>The provider in effect now. Read on every use, so a change applies without a restart.</summary>
    public async Task<MapsSettings> EffectiveAsync(CancellationToken ct = default)
    {
        var s = await ReadAsync(ct);
        return s.Provider is { } p && Providers.Contains(p)
            ? new MapsSettings(p, s.Key, "settings")
            : new MapsSettings(defaults.Provider, defaults.ApiKey, "configuration");
    }

    public async Task<MapsProviderView> GetAsync(CancellationToken ct = default)
    {
        var s = await ReadAsync(ct);
        var e = await EffectiveAsync(ct);
        string? warning = null;
        if (e.Source == "settings" && s.KeyUnreadable) warning = "The saved key cannot be read with the server's current Secrets:Key. Save the key again.";
        else if (e.Provider == "google" && e.ApiKey is null) warning = "Google is selected but no key is set, so plans use the straight-line estimate.";
        else if (!secrets.Available) warning = "The server has no Secrets:Key, so provider keys cannot be saved here.";
        return new MapsProviderView(e.Provider, e.ApiKey is not null || (e.Source == "settings" && s.RawKey is not null), Hint(e.ApiKey), e.Source, secrets.Available, warning);
    }

    public async Task<AdminResult<MapsProviderView>> SetAsync(MapsProviderInput i, Guid actor, string? ip, CancellationToken ct = default)
    {
        var provider = i.Provider?.Trim().ToLowerInvariant();
        if (provider is null || !Providers.Contains(provider)) return Fail<MapsProviderView>($"Provider must be one of: {string.Join(", ", Providers)}.");
        string? newKey = null;
        if (i.ApiKey is { Length: > 0 } k)
        {
            newKey = k.Trim();
            if (newKey.Length is < MinKeyLength or > MaxKeyLength || newKey.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
                return Fail<MapsProviderView>($"The API key must be {MinKeyLength} to {MaxKeyLength} characters with no spaces.");
            if (!secrets.Available) return Fail<MapsProviderView>("The server has no Secrets:Key, so provider keys cannot be saved. Ask the operator to set it.");
        }

        var before = await ReadAsync(ct);
        var removeKey = i.ApiKey is { Length: 0 };
        var keyAfter = newKey ?? (removeKey ? null : before.Key);
        if (provider == "google" && keyAfter is null)
            return Fail<MapsProviderView>(before.KeyUnreadable && !removeKey ? "The saved key cannot be read any more. Send the key again." : "Google needs an API key.");

        var values = new Dictionary<string, string> { [ProviderKey] = JsonOf(provider) };
        if (newKey is not null) values[ApiKeyKey] = JsonOf(secrets.Protect(newKey, ApiKeyKey));
        else if (removeKey) values[ApiKeyKey] = "null";

        var audit = new AuditRecord(actor, "provider.maps.update", "company_setting", "maps",
            BeforeJson: JsonOf(new { provider = before.Provider, keySet = before.RawKey is not null, keyHint = Hint(before.Key) }),
            AfterJson: JsonOf(new { provider, keySet = keyAfter is not null, keyHint = Hint(keyAfter), keyChanged = newKey is not null || (removeKey && before.RawKey is not null) }),
            Ip: ip);
        await store.SetSettingsAsync(values, actor, audit, ct);
        return AdminResult<MapsProviderView>.Ok(await GetAsync(ct));
    }

    /// <summary>Tries the key that was sent, or else the saved one, with the provider that was sent or else the one in effect. Saves nothing.</summary>
    public async Task<AdminResult<ProviderTestResult>> TestAsync(MapsProviderInput? i, CancellationToken ct = default)
    {
        var e = await EffectiveAsync(ct);
        var provider = string.IsNullOrWhiteSpace(i?.Provider) ? e.Provider : i!.Provider!.Trim().ToLowerInvariant();
        if (!Providers.Contains(provider)) return Fail<ProviderTestResult>($"Provider must be one of: {string.Join(", ", Providers)}.");
        if (provider == "none") return AdminResult<ProviderTestResult>.Ok(new(false, "NO_PROVIDER", "No maps provider is selected; plans use the straight-line estimate."));
        var key = string.IsNullOrWhiteSpace(i?.ApiKey) ? e.ApiKey : i!.ApiKey!.Trim();
        if (key is null) return AdminResult<ProviderTestResult>.Ok(new(false, "NO_KEY", "No API key is set."));
        var r = await tester.TestAsync(provider, key, ct);
        // never echo the key back, even if the provider's message quotes it
        return AdminResult<ProviderTestResult>.Ok(r with { Message = r.Message?.Replace(key, "***", StringComparison.Ordinal) });
    }

    /// <summary>Last four characters, the rest hidden.</summary>
    public static string? Hint(string? key) => key is null ? null : key.Length <= 8 ? "****" : "****" + key[^4..];

    private static string? Str(IReadOnlyDictionary<string, string> s, string key)
    {
        if (!s.TryGetValue(key, out var raw)) return null;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.ValueKind == JsonValueKind.String && doc.RootElement.GetString() is { Length: > 0 } v ? v : null;
        }
        catch (JsonException) { return null; }
    }
}
