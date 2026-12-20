using System.Net.Http.Json;
using System.Text.Json;
using AxilRep.Application.Admin;
using AxilRep.Application.Config;
using AxilRep.Infrastructure.Config;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace AxilRep.Tests;

public sealed class FakeConfigStore : ICompanyConfigStore
{
    public Dictionary<string, string> Settings { get; } = new();
    public List<ModuleInfo> Modules { get; } = [];

    public Task<IReadOnlyDictionary<string, string>> GetSettingsAsync(IReadOnlyCollection<string> prefixes, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyDictionary<string, string>>(Settings.Where(s => prefixes.Any(p => s.Key.StartsWith(p))).ToDictionary(s => s.Key, s => s.Value));

    public Task<IReadOnlyList<ModuleInfo>> GetModulesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ModuleInfo>>(Modules);

    public Task SetSettingAsync(string key, string jsonValue, Guid? updatedBy, CancellationToken ct = default, AuditRecord? audit = null)
    {
        Settings[key] = jsonValue;
        return Task.CompletedTask;
    }

    public List<AuditRecord> Audits { get; } = [];

    public Task SetSettingsAsync(IReadOnlyDictionary<string, string> jsonValues, Guid? updatedBy, AuditRecord audit, CancellationToken ct = default)
    {
        foreach (var (k, v) in jsonValues) Settings[k] = v;
        Audits.Add(audit);
        return Task.CompletedTask;
    }

    public Task<bool> SetModuleEnabledAsync(string code, bool enabled, Guid? updatedBy, CancellationToken ct = default, AuditRecord? audit = null)
    {
        var i = Modules.FindIndex(m => m.Code == code);
        if (i < 0) return Task.FromResult(false);
        if (audit is not null) Audits.Add(audit with { BeforeJson = $"{{\"enabled\":{Modules[i].Enabled.ToString().ToLowerInvariant()}}}", AfterJson = $"{{\"enabled\":{enabled.ToString().ToLowerInvariant()}}}" });
        Modules[i] = Modules[i] with { Enabled = enabled };
        return Task.FromResult(true);
    }
}

public class CompanyConfigServiceTests
{
    private readonly FakeConfigStore _store = new();

    [Fact]
    public async Task Empty_database_gives_neutral_defaults_and_no_company_name_is_hard_coded_beyond_the_product_name()
    {
        var c = await new CompanyConfigService(_store).GetPublicAsync();
        Assert.Equal("AXIL-REP", c.CompanyName);
        Assert.Equal("en", c.DefaultLocale);
        Assert.Equal(["en", "ar"], c.SupportedLocales);
        Assert.Empty(c.Modules);
    }

    [Fact]
    public async Task Company_values_replace_the_defaults_and_modules_come_in_sort_order()
    {
        _store.Settings["branding.company_name"] = "\"Acme Pharma\"";
        _store.Settings["branding.logo_url"] = "\"https://cdn.example/logo.png\"";
        _store.Settings["branding.primary_color"] = "\"#112233\"";
        _store.Settings["locale.default"] = "\"ar\"";
        _store.Settings["locale.supported"] = "[\"ar\",\"en\"]";
        _store.Modules.Add(new("orders", "Orders", "الطلبات", true, 20));
        _store.Modules.Add(new("catalog", "Catalog", "الكتالوج", false, 10));
        var c = await new CompanyConfigService(_store).GetPublicAsync();
        Assert.Equal("Acme Pharma", c.CompanyName);
        Assert.Equal("#112233", c.PrimaryColor);
        Assert.Equal("ar", c.DefaultLocale);
        Assert.Equal(["catalog", "orders"], c.Modules.Select(m => m.Code));
        Assert.False(c.Modules[0].Enabled);
    }

    [Fact]
    public async Task Only_branding_and_locale_settings_are_ever_read_for_the_public_endpoint()
    {
        _store.Settings["auth.password_token_hours"] = "24";
        _store.Settings["gps.sales_checkin_radius_m"] = "50";
        _store.Settings["sms.api_key"] = "\"secret\"";
        _store.Settings["branding.company_name"] = "\"X\"";
        var json = JsonSerializer.Serialize(await new CompanyConfigService(_store).GetPublicAsync());
        Assert.DoesNotContain("secret", json);
        Assert.DoesNotContain("gps", json);
        Assert.DoesNotContain("password", json);
    }

    [Fact]
    public async Task Broken_or_unexpected_values_fall_back_instead_of_failing()
    {
        _store.Settings["branding.company_name"] = "{not json";
        _store.Settings["branding.logo_url"] = "42";
        _store.Settings["locale.supported"] = "[\"fr\",\"de\"]";
        _store.Settings["locale.default"] = "\"fr\"";
        var c = await new CompanyConfigService(_store).GetPublicAsync();
        Assert.Equal("AXIL-REP", c.CompanyName);
        Assert.Equal("", c.LogoUrl);
        Assert.Equal(["en", "ar"], c.SupportedLocales);
        Assert.Equal("en", c.DefaultLocale);
    }

    [Fact]
    public async Task Default_locale_must_be_one_of_the_supported_locales()
    {
        _store.Settings["locale.supported"] = "[\"ar\"]";
        _store.Settings["locale.default"] = "\"en\"";
        Assert.Equal("ar", (await new CompanyConfigService(_store).GetPublicAsync()).DefaultLocale);
    }
}

public class ConfigApiTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Config_is_public_cacheable_and_never_leaks_internal_settings()
    {
        var store = new FakeConfigStore();
        store.Settings["branding.company_name"] = "\"Acme\"";
        store.Settings["auth.jwt_key"] = "\"super-secret\"";
        store.Modules.Add(new("orders", "Orders", "الطلبات", true, 1));
        var client = factory.WithWebHostBuilder(b => b.ConfigureServices(s =>
        {
            s.RemoveAll<ICompanyConfigStore>();
            s.AddSingleton<ICompanyConfigStore>(store);
        })).CreateClient();

        var r = await client.GetAsync("/config");
        Assert.Equal(System.Net.HttpStatusCode.OK, r.StatusCode);
        Assert.Contains("max-age", r.Headers.CacheControl!.ToString());
        var text = await r.Content.ReadAsStringAsync();
        Assert.DoesNotContain("super-secret", text);
        var body = JsonDocument.Parse(text).RootElement;
        Assert.Equal("Acme", body.GetProperty("companyName").GetString());
        Assert.Equal("orders", body.GetProperty("modules")[0].GetProperty("code").GetString());
    }
}

public class EfCompanyConfigStoreTests
{
    private static string Conn => Environment.GetEnvironmentVariable(PgFactAttribute.EnvVar)!;
    private static AxilDbContext NewDb() => new(new DbContextOptionsBuilder<AxilDbContext>().UseNpgsql(Conn).Options);

    [PgFact]
    public async Task Seeded_defaults_are_read_and_the_public_config_reflects_edits()
    {
        await using var db = NewDb();
        var store = new EfCompanyConfigStore(db);
        var admin = Guid.NewGuid();
        await using (var c = new NpgsqlConnection(Conn))
        {
            await c.OpenAsync();
            await new NpgsqlCommand($"INSERT INTO app_user (id, full_name, email) VALUES ('{admin}', 'A', '{admin:N}@t.com')", c).ExecuteNonQueryAsync();
        }

        var before = await new CompanyConfigService(store).GetPublicAsync();
        Assert.Equal(14, before.Modules.Count);
        Assert.Contains("en", before.SupportedLocales);

        await store.SetSettingAsync("branding.company_name", "\"Acme Pharma\"", admin);
        await store.SetSettingAsync("branding.tagline_test", "\"x\"", admin);   // new key is inserted
        Assert.True(await store.SetModuleEnabledAsync("marketing", false, admin));
        Assert.False(await store.SetModuleEnabledAsync("no_such_module", true, admin));

        await using var db2 = NewDb();
        var after = await new CompanyConfigService(new EfCompanyConfigStore(db2)).GetPublicAsync();
        Assert.Equal("Acme Pharma", after.CompanyName);
        Assert.False(after.Modules.Single(m => m.Code == "marketing").Enabled);

        // restore so other runs see the seeded defaults
        await store.SetSettingAsync("branding.company_name", "\"AXIL-REP\"", null);
        await store.SetModuleEnabledAsync("marketing", true, null);
    }

    [PgFact]
    public async Task Several_settings_and_the_given_audit_row_are_written_together()
    {
        await using var db = NewDb();
        var store = new EfCompanyConfigStore(db);
        var admin = Guid.NewGuid();
        await using (var c = new NpgsqlConnection(Conn))
        {
            await c.OpenAsync();
            await new NpgsqlCommand($"INSERT INTO app_user (id, full_name, email) VALUES ('{admin}', 'A', '{admin:N}@t.com')", c).ExecuteNonQueryAsync();
        }
        var tag = Guid.NewGuid().ToString("N")[..8];
        await store.SetSettingsAsync(new Dictionary<string, string> { [$"test_{tag}.provider"] = "\"google\"", [$"test_{tag}.api_key"] = "\"v1:sealed\"" }, admin,
            new AuditRecord(admin, "provider.test.update", "company_setting", $"test_{tag}", AfterJson: "{\"keySet\":true}"));
        await store.SetSettingsAsync(new Dictionary<string, string> { [$"test_{tag}.api_key"] = "null" }, admin,
            new AuditRecord(admin, "provider.test.update", "company_setting", $"test_{tag}", AfterJson: "{\"keySet\":false}"));

        await using var db2 = NewDb();
        var s = await new EfCompanyConfigStore(db2).GetSettingsAsync([$"test_{tag}."]);
        Assert.Equal("\"google\"", s[$"test_{tag}.provider"]);
        Assert.Equal("null", s[$"test_{tag}.api_key"]);
        var audits = await db2.AuditLog.Where(a => a.EntityId == $"test_{tag}").ToListAsync();
        Assert.Equal(2, audits.Count);
        Assert.DoesNotContain(audits, a => (a.AfterData ?? "").Contains("sealed") || (a.BeforeData ?? "").Contains("sealed"));   // written as given, values not copied in
    }

    [PgFact]
    public async Task Settings_are_filtered_by_prefix_at_the_store()
    {
        await using var db = NewDb();
        var s = await new EfCompanyConfigStore(db).GetSettingsAsync(["branding."]);
        Assert.All(s.Keys, k => Assert.StartsWith("branding.", k));
        Assert.DoesNotContain("gps.sales_checkin_radius_m", s.Keys);
    }
}
