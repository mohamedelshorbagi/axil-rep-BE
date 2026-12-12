using System.Globalization;
using System.Text.Json;
using AxilRep.Application.Admin;
using AxilRep.Application.Notifications;

namespace AxilRep.Application.District;

/// <summary>
/// The manager's sample desk: the month's planned units per rep and product, the reps' requests for more units, and what was handed out.
/// A manager works with the reps below them in the manager tree (an admin with every rep). A request's first decision is final: an approval puts
/// the units in the rep's bag once, a rejection needs a reason. Planning a month's units does not move stock; the bag changes only through movements.
/// </summary>
public sealed class TeamSampleService(IDistrictStore store, NotificationService notify)
{
    public const int MaxUnits = 100_000, MaxRows = 5_000, MaxReason = 500, MaxReportDays = 366;
    private static AdminResult<T> Fail<T>(AdminError e, string m) => AdminResult<T>.Fail(e, m);
    private static string Json(object o) => JsonSerializer.Serialize(o, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    /// <summary>A month written YYYY-MM, as its first day.</summary>
    public static DateOnly? ParseMonth(string? month) =>
        month is not null && DateOnly.TryParseExact(month.Trim() + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    private async Task<bool> ArabicAsync(DistrictCaller who, CancellationToken ct) => await store.LocaleAsync(who.UserId, ct) == "ar";

    public async Task<AdminResult<Allocation>> AllocationAsync(string? month, DistrictCaller who, CancellationToken ct = default)
    {
        if (ParseMonth(month) is not { } m) return Fail<Allocation>(AdminError.Invalid, "Give the month as YYYY-MM.");
        return AdminResult<Allocation>.Ok(await BuildAsync(m, who, ct));
    }

    private async Task<Allocation> BuildAsync(DateOnly month, DistrictCaller who, CancellationToken ct)
    {
        var team = await store.TeamAsync(who.UserId, who.Global, ct);
        var products = await store.SampleProductsAsync(await ArabicAsync(who, ct), ct);
        var cells = await store.AllocationsAsync(month, team.Select(r => r.Id).ToArray(), ct);
        var reps = team.Select(r => new AllocationRep(r.Id, r.Name, cells.Where(c => c.RepId == r.Id).ToDictionary(c => c.ProductId, c => c.Units))).ToList();
        var ids = products.Select(p => p.Id).ToHashSet();
        var batches = (await store.BatchesAsync(ct)).Where(b => ids.Contains(b.ProductId)).ToList();
        return new Allocation(month.ToString("yyyy-MM", CultureInfo.InvariantCulture), products, reps, batches);
    }

    /// <summary>Saves the changed cells of the month (0 clears a plan). Every rep must be in the caller's team and every product active.</summary>
    public async Task<AdminResult<Allocation>> SaveAllocationAsync(SaveAllocationRequest r, DistrictCaller who, string? ip, CancellationToken ct = default)
    {
        if (ParseMonth(r.Month) is not { } m) return Fail<Allocation>(AdminError.Invalid, "Give the month as YYYY-MM.");
        var rows = r.Rows ?? [];
        if (rows.Count is 0 or > MaxRows) return Fail<Allocation>(AdminError.Invalid, $"Send from 1 to {MaxRows} rows.");
        if (rows.Any(x => x.Units is < 0 or > MaxUnits)) return Fail<Allocation>(AdminError.Invalid, $"Units must be from 0 to {MaxUnits}.");
        if (rows.Select(x => (x.RepId, x.ProductId)).Distinct().Count() != rows.Count) return Fail<Allocation>(AdminError.Invalid, "A rep and product appear twice.");
        var team = (await store.TeamAsync(who.UserId, who.Global, ct)).Select(t => t.Id).ToHashSet();
        if (rows.Any(x => !team.Contains(x.RepId))) return Fail<Allocation>(AdminError.NotFound, "Rep not found.");
        var products = rows.Select(x => x.ProductId).Distinct().ToArray();
        if (await store.CountActiveProductsAsync(products, ct) != products.Length) return Fail<Allocation>(AdminError.Invalid, "Unknown or inactive product.");
        await store.SaveAllocationsAsync(m, rows, who.UserId,
            new AuditRecord(who.UserId, "samples.allocation_plan", "sample_allocation", m.ToString("yyyy-MM", CultureInfo.InvariantCulture), AfterJson: Json(new { rows }), Ip: ip), ct);
        return AdminResult<Allocation>.Ok(await BuildAsync(m, who, ct));
    }

    public async Task<AdminResult<SampleRequestPage>> RequestsAsync(string? status, int skip, int take, DistrictCaller who, CancellationToken ct = default)
    {
        var s = string.IsNullOrWhiteSpace(status) ? null : status.Trim().ToLowerInvariant();
        if (s is not (null or "pending" or "approved" or "rejected")) return Fail<SampleRequestPage>(AdminError.Invalid, "Unknown status.");
        var team = (await store.TeamAsync(who.UserId, who.Global, ct)).Select(t => t.Id).ToArray();
        return AdminResult<SampleRequestPage>.Ok(await store.SampleRequestsAsync(team, s, Math.Max(0, skip), Math.Clamp(take, 1, 100), await ArabicAsync(who, ct), ct));
    }

    public async Task<AdminResult<SampleRequestView>> DecideAsync(Guid id, DecideSampleRequest d, DistrictCaller who, string? ip, CancellationToken ct = default)
    {
        var reason = string.IsNullOrWhiteSpace(d.Reason) ? null : d.Reason.Trim();
        if (!d.Approve && reason is null) return Fail<SampleRequestView>(AdminError.Invalid, "Give a reason for the rejection.");
        if (reason?.Length > MaxReason) return Fail<SampleRequestView>(AdminError.Invalid, $"The reason is limited to {MaxReason} characters.");
        var arabic = await ArabicAsync(who, ct);
        var req = await store.SampleRequestAsync(id, arabic, ct);
        var team = (await store.TeamAsync(who.UserId, who.Global, ct)).Select(t => t.Id).ToHashSet();
        if (req is null || !team.Contains(req.RepId)) return Fail<SampleRequestView>(AdminError.NotFound, "Sample request not found.");
        var audit = new AuditRecord(who.UserId, d.Approve ? "sample_request.approve" : "sample_request.reject", "sample_request", id.ToString(),
            AfterJson: Json(new { approve = d.Approve, reason, req.Units, req.ProductId }), Ip: ip);
        switch (await store.DecideSampleRequestAsync(id, d.Approve, reason, who.UserId, audit, ct))
        {
            case DecideOutcome.NotFound: return Fail<SampleRequestView>(AdminError.NotFound, "Sample request not found.");
            case DecideOutcome.AlreadyDecided: return Fail<SampleRequestView>(AdminError.Conflict, "This request was already decided.");
        }
        var after = (await store.SampleRequestAsync(id, arabic, ct))!;
        await TellAsync(after, reason, ct);
        return AdminResult<SampleRequestView>.Ok(after);
    }

    private async Task TellAsync(SampleRequestView r, string? reason, CancellationToken ct)
    {
        try
        {
            var locale = await store.LocaleAsync(r.RepId, ct);
            var product = (await store.SampleRequestAsync(r.Id, locale == "ar", ct))?.ProductName ?? r.ProductName;
            var args = new Dictionary<string, string> { ["units"] = r.Units.ToString(CultureInfo.InvariantCulture), ["product"] = product, ["reason"] = reason ?? "" };
            await notify.NotifyAsync(new NotifyRequest(r.RepId, r.Status == "approved" ? "sample_request.approved" : "sample_request.rejected", args, locale, "sample_request", r.Id), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { /* a failed notice never undoes the decision */ }
    }

    /// <summary>Samples handed out in visits from <paramref name="from"/> to <paramref name="to"/> (company days, both included).</summary>
    public async Task<AdminResult<SamplesReport>> ReportAsync(DateOnly? from, DateOnly? to, DistrictCaller who, CancellationToken ct = default)
    {
        if (from is not { } f || to is not { } t) return Fail<SamplesReport>(AdminError.Invalid, "Give from and to dates (YYYY-MM-DD).");
        if (t < f) return Fail<SamplesReport>(AdminError.Invalid, "The end date is before the start date.");
        if (t.DayNumber - f.DayNumber >= MaxReportDays) return Fail<SamplesReport>(AdminError.Invalid, $"A report covers at most {MaxReportDays} days.");
        var team = (await store.TeamAsync(who.UserId, who.Global, ct)).Select(x => x.Id).ToArray();
        return AdminResult<SamplesReport>.Ok(await store.SamplesReportAsync(team, f, t, await ArabicAsync(who, ct), ct));
    }
}
