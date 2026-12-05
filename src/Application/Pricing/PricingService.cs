using AxilRep.Application.Admin;

namespace AxilRep.Application.Pricing;

public sealed record PricingRule(string Key, decimal Value, string Unit, string Description, DateTimeOffset UpdatedAt);

/// <summary>The rules the order and loyalty code reads. Always built from the saved rows, so an edit applies to the next order.</summary>
public sealed record PricingSnapshot(
    decimal CashDiscountPct, decimal SpecialDiscountThresholdEgp, decimal PointValueEgp, decimal EgpPerPoint, int PointsExpiryMonths);

public interface IPricingStore
{
    Task<IReadOnlyList<PricingRule>> ListAsync(CancellationToken ct = default);
    Task<PricingRule?> GetAsync(string key, CancellationToken ct = default);
    /// <summary>Saves the value and the audit record in one transaction; the store fills before/after. Null when the key does not exist.</summary>
    Task<PricingRule?> UpdateAsync(string key, decimal value, Guid? updatedBy, AuditRecord audit, CancellationToken ct = default);
}

public sealed class PricingService(IPricingStore store)
{
    public const string CashDiscountPct = "cash_discount_pct";
    public const string SpecialDiscountThresholdEgp = "special_discount_threshold_egp";
    public const string PointValueEgp = "point_value_egp";
    public const string EgpPerPoint = "egp_per_point";
    public const string PointsExpiryMonths = "points_expiry_months";

    public Task<IReadOnlyList<PricingRule>> ListAsync(CancellationToken ct = default) => store.ListAsync(ct);

    /// <summary>Reads every time (no cache) so a saved change is used by the very next order. Fails loudly when the seed is missing.</summary>
    public async Task<PricingSnapshot> GetSnapshotAsync(CancellationToken ct = default)
    {
        var rules = (await store.ListAsync(ct)).ToDictionary(r => r.Key, r => r.Value);
        decimal Need(string key) => rules.TryGetValue(key, out var v)
            ? v : throw new InvalidOperationException($"Pricing rule '{key}' is missing. Apply the axil-rep-DB seed.");
        return new PricingSnapshot(Need(CashDiscountPct), Need(SpecialDiscountThresholdEgp), Need(PointValueEgp), Need(EgpPerPoint), (int)Need(PointsExpiryMonths));
    }

    /// <summary>Rules are a fixed set created by the database seed: they can be edited, not added or removed.</summary>
    public async Task<AdminResult<PricingRule>> UpdateAsync(string key, decimal value, Guid actor, string? ip, CancellationToken ct = default)
    {
        var rule = await store.GetAsync(key, ct);
        if (rule is null) return AdminResult<PricingRule>.Fail(AdminError.NotFound, "Rule not found");
        var error = Validate(rule, value);
        if (error is not null) return AdminResult<PricingRule>.Fail(AdminError.Invalid, error);
        if (rule.Value == value) return AdminResult<PricingRule>.Ok(rule);

        var updated = await store.UpdateAsync(key, value, actor, new AuditRecord(actor, "pricing_rule.update", "pricing_rule", key, Ip: ip), ct);
        return updated is null ? AdminResult<PricingRule>.Fail(AdminError.NotFound, "Rule not found") : AdminResult<PricingRule>.Ok(updated);
    }

    private static string? Validate(PricingRule rule, decimal value)
    {
        if (value < 0) return "The value cannot be negative";
        if (value >= 10_000_000_000m || decimal.Round(value, 4) != value) return "The value has too many digits (at most 4 decimals)";
        switch (rule.Unit)
        {
            case "percent" when value > 100: return "A percentage cannot be more than 100";
            case "months" when value < 1 || value > 120 || value != decimal.Truncate(value): return "Months must be a whole number from 1 to 120";
            case "points" when value != decimal.Truncate(value): return "Points must be a whole number";
        }
        if (rule.Key == EgpPerPoint && value <= 0) return "EGP per point must be more than zero";
        return null;
    }
}
