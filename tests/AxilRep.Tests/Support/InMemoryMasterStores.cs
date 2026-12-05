using AxilRep.Application.Admin;
using AxilRep.Application.MasterData;
using AxilRep.Application.Pricing;

namespace AxilRep.Tests.Support;

public sealed class InMemoryPricingStore : IPricingStore
{
    public List<PricingRule> Rules { get; } =
    [
        new("cash_discount_pct", 2m, "percent", "Cash discount", DateTimeOffset.UtcNow),
        new("special_discount_threshold_egp", 5000m, "egp", "Threshold", DateTimeOffset.UtcNow),
        new("point_value_egp", 0.10m, "egp", "Point value", DateTimeOffset.UtcNow),
        new("egp_per_point", 10m, "egp", "EGP per point", DateTimeOffset.UtcNow),
        new("points_expiry_months", 12m, "months", "Expiry", DateTimeOffset.UtcNow)
    ];
    public List<AuditRecord> Audits { get; } = [];

    public Task<IReadOnlyList<PricingRule>> ListAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<PricingRule>>(Rules.ToList());
    public Task<PricingRule?> GetAsync(string key, CancellationToken ct = default) => Task.FromResult(Rules.FirstOrDefault(r => r.Key == key));

    public Task<PricingRule?> UpdateAsync(string key, decimal value, Guid? updatedBy, AuditRecord audit, CancellationToken ct = default)
    {
        var i = Rules.FindIndex(r => r.Key == key);
        if (i < 0) return Task.FromResult<PricingRule?>(null);
        Audits.Add(audit with { BeforeJson = Rules[i].Value.ToString(), AfterJson = value.ToString() });
        Rules[i] = Rules[i] with { Value = value, UpdatedAt = DateTimeOffset.UtcNow };
        return Task.FromResult<PricingRule?>(Rules[i]);
    }
}

public sealed class InMemoryMasterDataStore : IMasterDataStore
{
    public Dictionary<MasterList, List<MasterItem>> Lists { get; } = Enum.GetValues<MasterList>().ToDictionary(l => l, _ => new List<MasterItem>());
    public List<AuditRecord> Audits { get; } = [];
    public HashSet<Guid> InUse { get; } = [];

    public Task<IReadOnlyList<MasterItem>> ListAsync(MasterList list, string? kind, bool includeInactive, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<MasterItem>>(Lists[list].Where(i => (includeInactive || i.Active) && (kind is null || i.Kind == kind)).OrderBy(i => i.Code).ToList());

    public Task<MasterItem?> GetAsync(MasterList list, Guid id, CancellationToken ct = default) => Task.FromResult(Lists[list].FirstOrDefault(i => i.Id == id));

    public Task<bool> CodeTakenAsync(MasterList list, string code, string? kind, Guid? exceptId, CancellationToken ct = default) =>
        Task.FromResult(Lists[list].Any(i => i.Code == code && i.Id != exceptId && (list != MasterList.Classes || i.Kind == kind)));

    public Task<Guid?> GetParentIdAsync(Guid areaId, CancellationToken ct = default) => Task.FromResult(Lists[MasterList.Areas].FirstOrDefault(a => a.Id == areaId)?.ParentId);

    public Task<Guid> CreateAsync(MasterList list, MasterInput i, AuditRecord audit, CancellationToken ct = default)
    {
        var id = Guid.NewGuid();
        Lists[list].Add(new MasterItem(id, i.Code, i.NameEn, i.NameAr, i.Active, i.ParentId, i.Kind, i.SortOrder));
        Audits.Add(audit with { EntityId = id.ToString() });
        return Task.FromResult(id);
    }

    public Task UpdateAsync(MasterList list, Guid id, MasterInput i, AuditRecord audit, CancellationToken ct = default)
    {
        var l = Lists[list];
        l[l.FindIndex(x => x.Id == id)] = new MasterItem(id, i.Code, i.NameEn, i.NameAr, i.Active, i.ParentId, i.Kind, i.SortOrder);
        Audits.Add(audit);
        return Task.CompletedTask;
    }

    public Task<DeleteOutcome> DeleteAsync(MasterList list, Guid id, AuditRecord audit, CancellationToken ct = default)
    {
        if (InUse.Contains(id)) return Task.FromResult(DeleteOutcome.InUse);
        if (Lists[list].RemoveAll(x => x.Id == id) == 0) return Task.FromResult(DeleteOutcome.NotFound);
        Audits.Add(audit);
        return Task.FromResult(DeleteOutcome.Deleted);
    }
}
