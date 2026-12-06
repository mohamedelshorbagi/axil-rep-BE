using AxilRep.Application.Admin;

namespace AxilRep.Application.Marketing;

public static class MarketingStatus { public const string Pending = "pending", Approved = "approved", Rejected = "rejected", Cancelled = "cancelled"; }

public sealed record MarketingRequestView(Guid Id, Guid RepId, string RepName, Guid DoctorId, string DoctorName, Guid? DoctorAreaId, string Activity, string? Details, DateOnly? PlannedDate,
    decimal RequestedAmount, string Status, Guid? DecidedBy, DateTimeOffset? DecidedAt, string? RejectReason, decimal SpentTotal, DateTimeOffset CreatedAt);
public sealed record MarketingRequestInput(Guid DoctorId, string Activity, string? Details, DateOnly? PlannedDate, decimal RequestedAmount, Guid? ClientRequestId);
public sealed record DecideRequest(bool Approve, string? Reason);
public sealed record SpendInput(decimal Amount, DateOnly SpentOn, Guid? ReceiptFileId, string? Note);
public sealed record SpendView(Guid Id, Guid RequestId, decimal Amount, DateOnly SpentOn, Guid? ReceiptFileId, string? Note, DateTimeOffset CreatedAt);
public sealed record MarketingQuery(string? Status, Guid? DoctorId, Guid? RepId, int Skip, int Take);
public sealed record MarketingFilter(Guid? OnlyRep, IReadOnlyList<Guid>? Areas);
public sealed record MarketingPage(IReadOnlyList<MarketingRequestView> Items, int Total);
public sealed record MarketingCaller(Guid UserId, bool CanManage, IReadOnlyList<string> Scopes);
public sealed record DoctorRef(Guid Id, Guid? AreaId, Guid? RepId, bool Active);

public sealed record SalesUploadRow(string? PharmacyCode, string? Month, decimal? Amount);
public sealed record SalesPreviewRow(int Line, string? PharmacyCode, DateOnly? Month, decimal? Amount, Guid? PharmacyId, string? Error);
public sealed record SalesPreview(IReadOnlyList<SalesPreviewRow> Rows, int Valid, int Invalid);
public sealed record SalesImportRow(Guid PharmacyId, DateOnly Month, decimal Amount);
public sealed record PharmacyCodeRef(Guid Id, Guid? AreaId);

/// <summary>Inputs of the ROI report. Months are the first day of the month; the previous period is the same number of months right before.</summary>
public sealed record RoiPeriod(DateOnly From, DateOnly To, DateOnly PrevFrom, DateOnly PrevTo);
public sealed record DoctorRoiData(Guid DoctorId, string DoctorName, Guid? RepId, string? RepName, decimal Cost, decimal CurrentSales, decimal PreviousSales);
/// <summary>One pharmacy of a rep's doctors with its sales in both periods; a pharmacy linked to several doctors of the rep appears once.</summary>
public sealed record RepPharmacySales(Guid RepId, string RepName, Guid PharmacyId, decimal CurrentSales, decimal PreviousSales);
public sealed record RoiData(IReadOnlyList<DoctorRoiData> Doctors, IReadOnlyList<RepPharmacySales> Pharmacies);

public sealed record RoiLine(Guid Id, string Name, decimal Cost, decimal CurrentSales, decimal PreviousSales, decimal Increase, decimal? Roi);
public sealed record RoiReport(string From, string To, string PreviousFrom, string PreviousTo, IReadOnlyList<RoiLine> Doctors, IReadOnlyList<RoiLine> Reps, RoiLine Total);

public enum DecideOutcome { Ok, NotFound, NotPending }

public interface IMarketingStore
{
    Task<DoctorRef?> GetDoctorAsync(Guid doctorId, CancellationToken ct = default);
    /// <summary>Stores the request; a repeat of the same client id returns the stored one.</summary>
    Task<Guid> CreateRequestAsync(Guid repId, MarketingRequestInput i, AuditRecord audit, CancellationToken ct = default);
    Task<MarketingRequestView?> GetRequestAsync(Guid id, CancellationToken ct = default);
    Task<MarketingPage> ListRequestsAsync(MarketingQuery q, MarketingFilter f, CancellationToken ct = default);
    Task<DecideOutcome> DecideAsync(Guid id, bool approve, Guid by, string? reason, AuditRecord audit, CancellationToken ct = default);
    Task<DecideOutcome> CancelAsync(Guid id, AuditRecord audit, CancellationToken ct = default);
    /// <summary>False when the request is not approved (the database refuses spend on anything else).</summary>
    Task<bool> AddSpendAsync(Guid requestId, SpendInput i, Guid by, AuditRecord audit, CancellationToken ct = default);
    Task<IReadOnlyList<SpendView>> SpendsAsync(Guid requestId, CancellationToken ct = default);
    Task<IReadOnlyDictionary<string, PharmacyCodeRef>> ResolvePharmaciesAsync(IReadOnlyList<string> codes, CancellationToken ct = default);
    Task<int> UpsertSalesAsync(IReadOnlyList<SalesImportRow> rows, Guid by, AuditRecord audit, CancellationToken ct = default);
    Task<RoiData> RoiDataAsync(RoiPeriod p, MarketingFilter f, CancellationToken ct = default);
}

public static class RoiCalculator
{
    /// <summary>Sales increase against the preceding equal period (negative when sales fell).</summary>
    public static decimal Increase(decimal current, decimal previous) => current - previous;

    /// <summary>ROI = (increase - cost) / cost. With no cost it cannot be computed (null), never a division by zero.</summary>
    public static decimal? Roi(decimal increase, decimal cost) => cost <= 0 ? null : Math.Round((increase - cost) / cost, 4, MidpointRounding.AwayFromZero);

    public static RoiLine Line(Guid id, string name, decimal cost, decimal current, decimal previous)
    {
        var inc = Increase(current, previous);
        return new RoiLine(id, name, cost, current, previous, inc, Roi(inc, cost));
    }

    /// <summary>The period of the same length that ends the month before <paramref name="from"/>.</summary>
    public static RoiPeriod Period(DateOnly from, DateOnly to)
    {
        var months = (to.Year - from.Year) * 12 + to.Month - from.Month + 1;
        return new RoiPeriod(from, to, from.AddMonths(-months), from.AddMonths(-1));
    }
}
