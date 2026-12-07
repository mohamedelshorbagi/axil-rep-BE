using AxilRep.Application.Admin;
using AxilRep.Application.Orders;

namespace AxilRep.Application.Reports;

/// <summary>Management reports as tables. A manager sees the areas in their scope; every report can be exported as CSV by the endpoint. (Targets, marketing ROI and the SMS report have their own endpoints.)</summary>
public sealed class ReportService(IReportStore store, TimeProvider clock)
{
    public static readonly string[] SalesGroups = ["month", "area", "product"];
    private static AdminResult<T> Fail<T>(AdminError e, string m) => AdminResult<T>.Fail(e, m);
    private static ReportScope ScopeOf(ReportCaller who) => new(OrderDeskService.AreasOf(new DeskCaller(who.UserId, who.Scopes)));

    private static string? CheckPeriod(DateOnly from, DateOnly to) => to < from ? "The end is before the start." : to.DayNumber - from.DayNumber > 800 ? "A report covers at most two years." : null;
    private static (DateTimeOffset From, DateTimeOffset To) Range(DateOnly from, DateOnly to) => (new(from.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), new(to.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero));

    public async Task<AdminResult<ReportTable>> SalesAsync(DateOnly from, DateOnly to, string? groupBy, ReportCaller who, CancellationToken ct = default)
    {
        if (!who.CanView) return Fail<ReportTable>(AdminError.Forbidden, "No access to reports.");
        var g = (groupBy ?? "month").ToLowerInvariant();
        if (!SalesGroups.Contains(g)) return Fail<ReportTable>(AdminError.Invalid, "Group by month, area or product.");
        if (CheckPeriod(from, to) is { } e) return Fail<ReportTable>(AdminError.Invalid, e);
        var (f, t) = Range(from, to);
        var rows = await store.SalesAsync(f, t, g, ScopeOf(who), ct);
        return AdminResult<ReportTable>.Ok(new($"Sales by {g}", [g, "name", "orders", "units", "amount_egp"], rows.Select(r => (IReadOnlyList<object?>)[r.Key, r.Label, r.Orders, r.Units, r.Amount]).ToList()));
    }

    public async Task<AdminResult<ReportTable>> VisitsAsync(DateOnly from, DateOnly to, ReportCaller who, CancellationToken ct = default)
    {
        if (!who.CanView) return Fail<ReportTable>(AdminError.Forbidden, "No access to reports.");
        if (CheckPeriod(from, to) is { } e) return Fail<ReportTable>(AdminError.Invalid, e);
        var (f, t) = Range(from, to);
        var rows = await store.VisitsAsync(f, t, ScopeOf(who), ct);
        return AdminResult<ReportTable>.Ok(new("Visits by rep", ["rep", "visits", "completed", "outside_zone", "mock_location"], rows.Select(r => (IReadOnlyList<object?>)[r.RepName, r.Visits, r.Completed, r.OutsideZone, r.Mocked]).ToList()));
    }

    public async Task<AdminResult<ReportTable>> FlaggedAsync(DateOnly from, DateOnly to, ReportCaller who, CancellationToken ct = default)
    {
        if (!who.CanView) return Fail<ReportTable>(AdminError.Forbidden, "No access to reports.");
        if (CheckPeriod(from, to) is { } e) return Fail<ReportTable>(AdminError.Invalid, e);
        var (f, t) = Range(from, to);
        var rows = await store.FlaggedAsync(f, t, ScopeOf(who), ct);
        return AdminResult<ReportTable>.Ok(new("Flagged check-ins", ["source", "rep", "at", "within_zone", "mock_location", "distance_m", "reason"],
            rows.Select(r => (IReadOnlyList<object?>)[r.Source, r.RepName, r.At.ToString("yyyy-MM-dd HH:mm"), r.WithinZone, r.Mock, r.DistanceM, r.Reason]).ToList()));
    }

    public async Task<AdminResult<ReportTable>> NotVisitedAsync(string? type, int? days, ReportCaller who, CancellationToken ct = default)
    {
        if (!who.CanView) return Fail<ReportTable>(AdminError.Forbidden, "No access to reports.");
        var ty = (type ?? "doctor").ToLowerInvariant();
        if (ty is not ("doctor" or "pharmacy")) return Fail<ReportTable>(AdminError.Invalid, "The type is doctor or pharmacy.");
        var d = days ?? 30;
        if (d is < 1 or > 730) return Fail<ReportTable>(AdminError.Invalid, "Days is from 1 to 730.");
        var rows = await store.NotVisitedAsync(ty, clock.GetUtcNow().AddDays(-d), ScopeOf(who), ct);
        var now = clock.GetUtcNow();
        return AdminResult<ReportTable>.Ok(new($"{ty}s not visited for {d} days", ["code", "name", "area", "last_visit", "days_since"],
            rows.Select(r => (IReadOnlyList<object?>)[r.Code, r.Name, r.Area, r.LastVisit?.ToString("yyyy-MM-dd"), r.LastVisit is null ? null : (int)(now - r.LastVisit.Value).TotalDays]).ToList()));
    }

    public async Task<AdminResult<ReportTable>> StockAsync(int? expiringInDays, ReportCaller who, CancellationToken ct = default)
    {
        if (!who.CanView) return Fail<ReportTable>(AdminError.Forbidden, "No access to reports.");
        if (expiringInDays is < 0 or > 3650) return Fail<ReportTable>(AdminError.Invalid, "Days is from 0 to 3650.");
        DateOnly? before = expiringInDays is { } n ? DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime).AddDays(n) : null;
        var rows = await store.StockAsync(before, ct);
        return AdminResult<ReportTable>.Ok(new(before is null ? "Stock on hand" : "Stock expiring soon", ["product_code", "product", "batch", "expiry", "units"],
            rows.Select(r => (IReadOnlyList<object?>)[r.ProductCode, r.ProductName, r.BatchNo, r.Expiry.ToString("yyyy-MM-dd"), r.Units]).ToList()));
    }

    /// <summary>CSV text; a text cell that starts with = + - @ is prefixed with an apostrophe so a spreadsheet does not run it as a formula.</summary>
    public static string ToCsv(ReportTable t)
    {
        static string Cell(object? v)
        {
            var s = v switch { null => "", bool b => b ? "true" : "false", decimal d => d.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture), IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture), _ => v.ToString() ?? "" };
            if (v is string && s.Length > 0 && "=+-@\t\r".Contains(s[0])) s = "'" + s;
            return s.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
        }
        var sb = new System.Text.StringBuilder();
        sb.Append(string.Join(',', t.Columns.Select(Cell))).Append("\r\n");
        foreach (var r in t.Rows) sb.Append(string.Join(',', r.Select(Cell))).Append("\r\n");
        return sb.ToString();
    }
}
