using AxilRep.Application.Admin;
using AxilRep.Application.Config;
using AxilRep.Infrastructure.Admin;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AxilRep.Infrastructure.Config;

public sealed class EfCompanyConfigStore(AxilDbContext db) : ICompanyConfigStore
{
    public async Task<IReadOnlyDictionary<string, string>> GetSettingsAsync(IReadOnlyCollection<string> prefixes, CancellationToken ct = default)
    {
        var all = await db.CompanySettings.AsNoTracking().ToListAsync(ct);
        return all.Where(s => prefixes.Any(p => s.Key.StartsWith(p, StringComparison.Ordinal)))
            .ToDictionary(s => s.Key, s => s.Value);
    }

    public async Task<IReadOnlyList<ModuleInfo>> GetModulesAsync(CancellationToken ct = default) =>
        (await db.AppModules.AsNoTracking().OrderBy(m => m.SortOrder).ToListAsync(ct))
        .Select(m => new ModuleInfo(m.Code, m.NameEn, m.NameAr, m.Enabled, m.SortOrder)).ToList();

    public async Task SetSettingAsync(string key, string jsonValue, Guid? updatedBy, CancellationToken ct = default, AuditRecord? audit = null)
    {
        var row = await db.CompanySettings.FirstOrDefaultAsync(s => s.Key == key, ct);
        var before = row?.Value;
        if (row is null) db.CompanySettings.Add(new CompanySettingRow { Key = key, Value = jsonValue, UpdatedBy = updatedBy, UpdatedAt = DateTimeOffset.UtcNow });
        else { row.Value = jsonValue; row.UpdatedBy = updatedBy; row.UpdatedAt = DateTimeOffset.UtcNow; }
        if (audit is not null) db.AuditLog.Add(EfAdminStore.ToRow(audit with { BeforeJson = before, AfterJson = jsonValue }));
        await db.SaveChangesAsync(ct);
    }

    public async Task SetSettingsAsync(IReadOnlyDictionary<string, string> jsonValues, Guid? updatedBy, AuditRecord audit, CancellationToken ct = default)
    {
        var keys = jsonValues.Keys.ToList();
        var rows = await db.CompanySettings.Where(s => keys.Contains(s.Key)).ToDictionaryAsync(s => s.Key, ct);
        foreach (var (key, value) in jsonValues)
        {
            if (rows.TryGetValue(key, out var row)) { row.Value = value; row.UpdatedBy = updatedBy; row.UpdatedAt = DateTimeOffset.UtcNow; }
            else db.CompanySettings.Add(new CompanySettingRow { Key = key, Value = value, UpdatedBy = updatedBy, UpdatedAt = DateTimeOffset.UtcNow });
        }
        db.AuditLog.Add(EfAdminStore.ToRow(audit));
        await db.SaveChangesAsync(ct);
    }

    public async Task<bool> SetModuleEnabledAsync(string code, bool enabled, Guid? updatedBy, CancellationToken ct = default, AuditRecord? audit = null)
    {
        var row = await db.AppModules.FirstOrDefaultAsync(m => m.Code == code, ct);
        if (row is null) return false;
        var was = row.Enabled;
        row.Enabled = enabled; row.UpdatedBy = updatedBy; row.UpdatedAt = DateTimeOffset.UtcNow;
        if (audit is not null)
            db.AuditLog.Add(EfAdminStore.ToRow(audit with { BeforeJson = $"{{\"enabled\":{(was ? "true" : "false")}}}", AfterJson = $"{{\"enabled\":{(enabled ? "true" : "false")}}}" }));
        await db.SaveChangesAsync(ct);
        return true;
    }
}
