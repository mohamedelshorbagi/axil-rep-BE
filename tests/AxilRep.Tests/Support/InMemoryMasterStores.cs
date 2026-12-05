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

public sealed class InMemoryProductStore : AxilRep.Application.Catalog.IProductStore
{
    public List<AxilRep.Application.Catalog.Product> Products { get; } = [];
    public HashSet<Guid> Lines { get; } = [];
    public List<AuditRecord> Audits { get; } = [];

    public Task<AxilRep.Application.Catalog.ProductPage> ListAsync(AxilRep.Application.Catalog.ProductQuery q, CancellationToken ct = default)
    {
        var rows = Products.Where(p => (q.IncludeInactive || p.Active) && (q.LineId is null || p.LineId == q.LineId)
            && (q.Search is null || p.Code.Contains(q.Search, StringComparison.OrdinalIgnoreCase) || p.NameEn.Contains(q.Search, StringComparison.OrdinalIgnoreCase) || p.NameAr.Contains(q.Search))).OrderBy(p => p.Code).ToList();
        return Task.FromResult(new AxilRep.Application.Catalog.ProductPage(rows.Skip(q.Skip).Take(q.Take).ToList(), rows.Count));
    }

    public Task<AxilRep.Application.Catalog.Product?> GetAsync(Guid id, CancellationToken ct = default) => Task.FromResult(Products.FirstOrDefault(p => p.Id == id));
    public Task<bool> CodeTakenAsync(string code, Guid? exceptId, CancellationToken ct = default) => Task.FromResult(Products.Any(p => p.Code == code && p.Id != exceptId));
    public Task<bool> LineExistsAsync(Guid lineId, CancellationToken ct = default) => Task.FromResult(Lines.Contains(lineId));

    public Task<Guid> CreateAsync(AxilRep.Application.Catalog.ProductInput i, AuditRecord audit, CancellationToken ct = default)
    {
        var id = Guid.NewGuid();
        Products.Add(From(id, i, "auto"));
        Audits.Add(audit with { EntityId = id.ToString() });
        return Task.FromResult(id);
    }

    public Task UpdateAsync(Guid id, AxilRep.Application.Catalog.ProductInput i, AuditRecord audit, CancellationToken ct = default)
    {
        var n = Products.FindIndex(p => p.Id == id);
        Products[n] = From(id, i, Products[n].AvailabilityOverride);
        Audits.Add(audit);
        return Task.CompletedTask;
    }

    public Task SetOverrideAsync(Guid id, string value, AuditRecord audit, CancellationToken ct = default)
    {
        var n = Products.FindIndex(p => p.Id == id);
        Products[n] = Products[n] with { AvailabilityOverride = value };
        Audits.Add(audit);
        return Task.CompletedTask;
    }

    private static AxilRep.Application.Catalog.Product From(Guid id, AxilRep.Application.Catalog.ProductInput i, string over) => new(id, i.Code, i.LineId, i.NameEn, i.NameAr, i.Dose, i.Pack,
        i.PharmacyPrice, i.PublicPrice, i.ProductDiscountPct, i.DescriptionEn, i.DescriptionAr, i.UseEn, i.UseAr, i.HowToEn, i.HowToAr, i.StorageEn, i.StorageAr, over, i.Active);
}

public sealed class FakeStock : AxilRep.Application.Catalog.IStockAvailability
{
    public Dictionary<Guid, int> Levels { get; } = [];
    public Task<IReadOnlyDictionary<Guid, int>> GetAvailableAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyDictionary<Guid, int>>(Levels.Where(l => ids.Contains(l.Key)).ToDictionary(l => l.Key, l => l.Value));
}
