using System.Text.Json;
using AxilRep.Application.Admin;

namespace AxilRep.Application.Notifications;

/// <summary>The three SMS kinds a pharmacy can turn off. Password links and resets have no switch and always go out; push is never affected.</summary>
public sealed record PharmacySmsSwitches(bool SpecialDiscount, bool Offers, bool Points);

public interface IPharmacySmsSwitchStore
{
    /// <summary>Null when the pharmacy does not exist.</summary>
    Task<PharmacySmsSwitches?> GetAsync(Guid pharmacyId, CancellationToken ct = default);

    /// <summary>Saves the switches and the audit record together; false when the pharmacy does not exist.</summary>
    Task<bool> SetAsync(Guid pharmacyId, PharmacySmsSwitches switches, AuditRecord audit, CancellationToken ct = default);
}

public static class SmsSwitchRules
{
    /// <summary>Whether an SMS for this event may be sent given the pharmacy's switches. Events without a switch are always allowed.</summary>
    public static bool Allows(string eventType, PharmacySmsSwitches s) => eventType switch
    {
        "special_discount.decided" => s.SpecialDiscount,
        _ when eventType.StartsWith("offer.", StringComparison.Ordinal) => s.Offers,
        _ when eventType.StartsWith("points.", StringComparison.Ordinal) => s.Points,
        _ => true,
    };
}

public sealed class PharmacySmsSwitchService(IPharmacySmsSwitchStore store)
{
    private static string Json(PharmacySmsSwitches s) => JsonSerializer.Serialize(s);

    public async Task<AdminResult<PharmacySmsSwitches>> GetAsync(Guid pharmacyId, CancellationToken ct = default)
    {
        var s = await store.GetAsync(pharmacyId, ct);
        return s is null ? AdminResult<PharmacySmsSwitches>.Fail(AdminError.NotFound, "Pharmacy not found.") : AdminResult<PharmacySmsSwitches>.Ok(s);
    }

    public async Task<AdminResult<PharmacySmsSwitches>> SetAsync(Guid pharmacyId, PharmacySmsSwitches next, Guid actor, string? ip, CancellationToken ct = default)
    {
        var before = await store.GetAsync(pharmacyId, ct);
        if (before is null) return AdminResult<PharmacySmsSwitches>.Fail(AdminError.NotFound, "Pharmacy not found.");
        if (before == next) return AdminResult<PharmacySmsSwitches>.Ok(before);
        var audit = new AuditRecord(actor, "pharmacy.sms_switches", "pharmacy", pharmacyId.ToString(), Json(before), Json(next), ip);
        return await store.SetAsync(pharmacyId, next, audit, ct)
            ? AdminResult<PharmacySmsSwitches>.Ok(next)
            : AdminResult<PharmacySmsSwitches>.Fail(AdminError.NotFound, "Pharmacy not found.");
    }
}
