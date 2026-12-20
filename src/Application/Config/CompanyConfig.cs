using System.Text.Json;
using AxilRep.Application.Admin;

namespace AxilRep.Application.Config;

public sealed record ModuleInfo(string Code, string NameEn, string NameAr, bool Enabled, int SortOrder);

/// <summary>What clients may see before signing in. Only branding and language settings, never secrets or internal rules.</summary>
public sealed record PublicConfig(
    string CompanyName, string LogoUrl, string PrimaryColor, string DefaultLocale,
    IReadOnlyList<string> SupportedLocales, IReadOnlyList<ModuleInfo> Modules);

public interface ICompanyConfigStore
{
    /// <summary>Settings as key and raw JSON value, for the given key prefixes.</summary>
    Task<IReadOnlyDictionary<string, string>> GetSettingsAsync(IReadOnlyCollection<string> prefixes, CancellationToken ct = default);
    Task<IReadOnlyList<ModuleInfo>> GetModulesAsync(CancellationToken ct = default);
    /// <summary>Inserts or updates one setting (raw JSON). Used by the admin screens.</summary>
    Task SetSettingAsync(string key, string jsonValue, Guid? updatedBy, CancellationToken ct = default, AuditRecord? audit = null);
    /// <summary>Inserts or updates several settings (raw JSON) and writes <paramref name="audit"/> exactly as given, in one transaction.
    /// For values that must not reach the audit log (credentials): the caller describes the change itself.</summary>
    Task SetSettingsAsync(IReadOnlyDictionary<string, string> jsonValues, Guid? updatedBy, AuditRecord audit, CancellationToken ct = default);
    /// <summary>False when the module code does not exist.</summary>
    /// <summary>When <paramref name="audit"/> is given the store fills before/after and writes it in the same transaction.</summary>
    Task<bool> SetModuleEnabledAsync(string code, bool enabled, Guid? updatedBy, CancellationToken ct = default, AuditRecord? audit = null);
}

public sealed class CompanyConfigService(ICompanyConfigStore store)
{
    /// <summary>Only these setting groups are ever returned by the public endpoint.</summary>
    public static readonly string[] PublicPrefixes = ["branding.", "locale."];

    public Task<IReadOnlyList<ModuleInfo>> GetModulesAsync(CancellationToken ct = default) => store.GetModulesAsync(ct);

    /// <summary>Switches a module on or off and records who did it. False when the code is unknown.</summary>
    public Task<bool> SetModuleEnabledAsync(string code, bool enabled, Guid actor, string? ip, CancellationToken ct = default) =>
        store.SetModuleEnabledAsync(code, enabled, actor, ct, new AuditRecord(actor, "module.toggle", "module", code, Ip: ip));

    public async Task<PublicConfig> GetPublicAsync(CancellationToken ct = default)
    {
        var settings = await store.GetSettingsAsync(PublicPrefixes, ct);
        var modules = await store.GetModulesAsync(ct);
        var locales = ReadStringArray(settings, "locale.supported");
        if (locales.Count == 0) locales = ["en", "ar"];
        var defaultLocale = ReadString(settings, "locale.default", "en");
        if (!locales.Contains(defaultLocale)) defaultLocale = locales[0];
        return new PublicConfig(
            ReadString(settings, "branding.company_name", "AXIL-REP"),
            ReadString(settings, "branding.logo_url", ""),
            ReadString(settings, "branding.primary_color", "#10b981"),
            defaultLocale, locales, modules.OrderBy(m => m.SortOrder).ToList());
    }

    private static string ReadString(IReadOnlyDictionary<string, string> s, string key, string fallback)
    {
        if (!s.TryGetValue(key, out var raw)) return fallback;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.ValueKind == JsonValueKind.String ? doc.RootElement.GetString() ?? fallback : fallback;
        }
        catch (JsonException) { return fallback; }
    }

    private static List<string> ReadStringArray(IReadOnlyDictionary<string, string> s, string key)
    {
        if (!s.TryGetValue(key, out var raw)) return [];
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];
            return doc.RootElement.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!)
                .Where(v => v is "en" or "ar").Distinct().ToList();
        }
        catch (JsonException) { return []; }
    }
}
