using AxilRep.Application.Admin;
using AxilRep.Application.Pricing;
using AxilRep.Infrastructure.Admin;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AxilRep.Infrastructure.Pricing;

public sealed class EfPricingStore(AxilDbContext db, TimeProvider clock) : IPricingStore
{
    private static PricingRule ToRule(PricingRuleRow r) => new(r.Key, r.Value, r.Unit, r.Description, r.UpdatedAt);

    public async Task<IReadOnlyList<PricingRule>> ListAsync(CancellationToken ct = default) =>
        (await db.PricingRules.AsNoTracking().OrderBy(r => r.Key).ToListAsync(ct)).Select(ToRule).ToList();

    public async Task<PricingRule?> GetAsync(string key, CancellationToken ct = default) =>
        await db.PricingRules.AsNoTracking().Where(r => r.Key == key).Select(r => new PricingRule(r.Key, r.Value, r.Unit, r.Description, r.UpdatedAt)).FirstOrDefaultAsync(ct);

    public async Task<PricingRule?> UpdateAsync(string key, decimal value, Guid? updatedBy, AuditRecord audit, CancellationToken ct = default)
    {
        var row = await db.PricingRules.FirstOrDefaultAsync(r => r.Key == key, ct);
        if (row is null) return null;
        var before = row.Value;
        row.Value = value;
        row.UpdatedBy = updatedBy;
        row.UpdatedAt = clock.GetUtcNow();
        db.AuditLog.Add(EfAdminStore.ToRow(audit with
        {
            BeforeJson = $"{{\"value\":{before.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"unit\":\"{row.Unit}\"}}",
            AfterJson = $"{{\"value\":{value.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"unit\":\"{row.Unit}\"}}"
        }));
        await db.SaveChangesAsync(ct);
        return ToRule(row);
    }
}
