using System.Globalization;
using System.Text.Json;
using AxilRep.Application.Admin;
using AxilRep.Application.Orders;

namespace AxilRep.Application.Targets;

/// <summary>
/// Rep targets and what has been achieved. A manager (targets.manage) sets targets for the reps of their areas, one by one or from a checked upload;
/// a rep reads only their own. Achievement is measured in the database: completed visits, the share of the rep's doctors visited, and delivered sales of the pharmacies
/// linked to the rep's doctors (each pharmacy counted once however many doctors it is linked to).
/// </summary>
public sealed class TargetService(ITargetStore store)
{
    public const int MaxRows = 2000;
    public const decimal MaxAmount = 1_000_000_000_000m;
    private static AdminResult<T> Fail<T>(AdminError e, string m) => AdminResult<T>.Fail(e, m);
    private static string Json(object o) => JsonSerializer.Serialize(o, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    internal static string? CheckAmount(string metric, decimal amount) =>
        amount < 0 || amount > MaxAmount || decimal.Round(amount, 2) != amount ? "Amount must be zero or more with at most two decimals."
        : metric == TargetMetric.Coverage && amount > 100 ? "Coverage is a percentage up to 100."
        : metric == TargetMetric.Visits && amount != decimal.Truncate(amount) ? "Visits must be a whole number."
        : null;

    private static string? CheckPeriod(DateOnly s, DateOnly e) =>
        e < s ? "The period end is before its start." : e.DayNumber - s.DayNumber > 366 ? "A period is at most a year." : null;

    private static bool RepInScope(TargetRep rep, TargetCaller who) =>
        who.Scopes.Contains("global") || rep.Areas.Any(a => OrderDeskService.InScope(a, who.Scopes));

    public async Task<AdminResult<TargetLine>> SetAsync(SetTargetRequest r, TargetCaller who, string? ip, CancellationToken ct = default)
    {
        if (!who.CanManage) return Fail<TargetLine>(AdminError.Forbidden, "Only a manager sets targets.");
        if (r.Metric is null || !TargetMetric.All.Contains(r.Metric)) return Fail<TargetLine>(AdminError.Invalid, "Metric must be value, visits or coverage.");
        if (CheckPeriod(r.PeriodStart, r.PeriodEnd) is { } pe) return Fail<TargetLine>(AdminError.Invalid, pe);
        if (CheckAmount(r.Metric, r.Amount) is { } ae) return Fail<TargetLine>(AdminError.Invalid, ae);
        var rep = await store.GetRepAsync(r.RepId, ct);
        if (rep is null || !rep.Active || !RepInScope(rep, who)) return Fail<TargetLine>(AdminError.NotFound, "Rep not found.");
        var before = (await store.ExistingAsync(r.PeriodStart, r.PeriodEnd, [r.RepId], ct)).TryGetValue((r.RepId, r.Metric), out var old) ? old : (decimal?)null;
        await store.UpsertAsync(r.PeriodStart, r.PeriodEnd, [new NewTarget(r.RepId, r.Metric, r.Amount)], who.UserId,
            new AuditRecord(who.UserId, "target.set", "target", r.RepId.ToString(), Json(new { r.Metric, amount = before }), Json(new { r.PeriodStart, r.PeriodEnd, r.Metric, r.Amount }), ip), ct);
        var line = (await store.ReportAsync(r.PeriodStart, r.PeriodEnd, new TargetFilter(null, r.RepId), r.RepId, ct)).First(l => l.Metric == r.Metric);
        return AdminResult<TargetLine>.Ok(line);
    }

    public async Task<AdminResult<TargetPreview>> PreviewAsync(TargetUploadRequest r, TargetCaller who, CancellationToken ct = default)
    {
        if (!who.CanManage) return Fail<TargetPreview>(AdminError.Forbidden, "Only a manager uploads targets.");
        if (CheckPeriod(r.PeriodStart, r.PeriodEnd) is { } pe) return Fail<TargetPreview>(AdminError.Invalid, pe);
        var rows = r.Rows ?? [];
        if (rows.Count == 0) return Fail<TargetPreview>(AdminError.Invalid, "The file has no rows.");
        if (rows.Count > MaxRows) return Fail<TargetPreview>(AdminError.Invalid, $"At most {MaxRows} rows per upload.");
        var emails = rows.Select(x => x.RepEmail?.Trim()).Where(e => !string.IsNullOrEmpty(e)).Distinct(StringComparer.OrdinalIgnoreCase).Select(e => e!).ToList();
        var reps = new Dictionary<string, TargetRep>(await store.FindRepsByEmailAsync(emails, ct), StringComparer.OrdinalIgnoreCase);
        var existing = await store.ExistingAsync(r.PeriodStart, r.PeriodEnd, reps.Values.Select(x => x.Id).Distinct().ToList(), ct);
        var seen = new HashSet<(Guid, string)>();
        var list = new List<TargetPreviewRow>();
        for (var i = 0; i < rows.Count; i++)
        {
            var x = rows[i]; var email = x.RepEmail?.Trim(); var metric = x.Metric?.Trim().ToLowerInvariant();
            string? err = null; Guid? repId = null; decimal? old = null;
            if (string.IsNullOrEmpty(email)) err = "Rep email is missing.";
            else if (!reps.TryGetValue(email, out var rep) || !rep.Active || !RepInScope(rep, who)) err = "Rep not found.";
            else repId = rep.Id;
            if (err is null)
            {
                if (metric is null || !TargetMetric.All.Contains(metric)) err = "Metric must be value, visits or coverage.";
                else if (x.Amount is null) err = "Amount is missing.";
                else if (CheckAmount(metric, x.Amount.Value) is { } ae) err = ae;
                else if (!seen.Add((repId!.Value, metric))) err = "The same rep and metric appear twice in the file.";
                else if (existing.TryGetValue((repId.Value, metric), out var o)) old = o;
            }
            list.Add(new TargetPreviewRow(i + 1, email, metric, x.Amount, repId, old, err));
        }
        return AdminResult<TargetPreview>.Ok(new TargetPreview(list, list.Count(l => l.Error is null), list.Count(l => l.Error is not null), list.Count(l => l.Error is null && l.ExistingAmount is not null)));
    }

    /// <summary>Saves the upload only when every row is valid; targets already set for the same rep, metric and period are replaced (the preview told the manager how many).</summary>
    public async Task<AdminResult<int>> ImportAsync(TargetUploadRequest r, TargetCaller who, string? ip, CancellationToken ct = default)
    {
        var pv = await PreviewAsync(r, who, ct);
        if (!pv.Succeeded) return Fail<int>(pv.Error!.Value, pv.Message!);
        if (pv.Value!.Invalid > 0) return Fail<int>(AdminError.Invalid, $"{pv.Value.Invalid} row(s) have errors; fix them and upload again.");
        var targets = pv.Value.Rows.Select(l => new NewTarget(l.RepId!.Value, l.Metric!, l.Amount!.Value)).ToList();
        var n = await store.UpsertAsync(r.PeriodStart, r.PeriodEnd, targets, who.UserId,
            new AuditRecord(who.UserId, "target.upload", "target", null, AfterJson: Json(new { r.PeriodStart, r.PeriodEnd, rows = targets.Count, replaced = pv.Value.Replaces }), Ip: ip), ct);
        return AdminResult<int>.Ok(n);
    }

    public async Task<AdminResult<TargetReport>> ReportAsync(DateOnly start, DateOnly end, Guid? repId, TargetCaller who, CancellationToken ct = default)
    {
        if (CheckPeriod(start, end) is { } pe) return Fail<TargetReport>(AdminError.Invalid, pe);
        // a rep reads only their own targets, whatever repId they send
        var filter = who.CanManage ? new TargetFilter(OrderDeskService.AreasOf(new DeskCaller(who.UserId, who.Scopes)), null) : new TargetFilter(null, who.UserId);
        var lines = await store.ReportAsync(start, end, filter, who.CanManage ? repId : null, ct);
        return AdminResult<TargetReport>.Ok(new TargetReport(start, end, lines));
    }

    public static decimal? Percent(decimal achieved, decimal target) => target <= 0 ? null : Math.Round(achieved * 100m / target, 2, MidpointRounding.AwayFromZero);

    public static bool TryDay(string? s, out DateOnly d) => DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d);
}

public sealed class ExpenseService(IExpenseStore store)
{
    public const int MaxDescription = 500, MaxReason = 500;
    public const decimal MaxAmount = 10_000_000m;
    private static AdminResult<T> Fail<T>(AdminError e, string m) => AdminResult<T>.Fail(e, m);
    private static string Json(object o) => JsonSerializer.Serialize(o, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static TargetFilter FilterOf(TargetCaller who) => who.CanManage ? new(OrderDeskService.AreasOf(new DeskCaller(who.UserId, who.Scopes)), null) : new(null, who.UserId);

    /// <summary>A manager sees a claim when its rep works in one of their areas; a rep sees their own.</summary>
    private async Task<bool> SeesAsync(ExpenseView v, TargetCaller who, CancellationToken ct)
    {
        if (!who.CanManage) return v.RepId == who.UserId;
        if (who.Scopes.Contains("global")) return true;
        return (await store.RepAreasAsync(v.RepId, ct)).Any(a => OrderDeskService.InScope(a, who.Scopes));
    }

    public async Task<AdminResult<ExpenseView>> SubmitAsync(ExpenseInput i, TargetCaller who, DateOnly today, string? ip, CancellationToken ct = default)
    {
        if (i.Amount <= 0 || i.Amount > MaxAmount || decimal.Round(i.Amount, 2) != i.Amount) return Fail<ExpenseView>(AdminError.Invalid, "Amount must be above zero with at most two decimals.");
        if (i.ExpenseDate > today.AddDays(1)) return Fail<ExpenseView>(AdminError.Invalid, "The expense date cannot be in the future.");
        var desc = Blank(i.Description);
        if ((desc?.Length ?? 0) > MaxDescription) return Fail<ExpenseView>(AdminError.Invalid, $"The description is limited to {MaxDescription} characters.");
        if (!await store.ExpenseTypeActiveAsync(i.ExpenseTypeId, ct)) return Fail<ExpenseView>(AdminError.Invalid, "Unknown or inactive expense type.");
        if (!await store.ReceiptUsableAsync(i.ReceiptFileId, ct)) return Fail<ExpenseView>(AdminError.Invalid, "The receipt was not found or is already used by another claim.");
        var n = i with { Description = desc };
        var id = await store.CreateAsync(who.UserId, n, new AuditRecord(who.UserId, "expense.submit", "expense_claim", null, AfterJson: Json(n), Ip: ip), ct);
        if (id is null) return Fail<ExpenseView>(AdminError.Conflict, "The receipt is already used by another claim.");
        return AdminResult<ExpenseView>.Ok((await store.GetAsync(id.Value, ct))!);
    }

    public async Task<AdminResult<ExpensePage>> ListAsync(ExpenseQuery q, TargetCaller who, CancellationToken ct = default)
    {
        if (q.Status is not null && q.Status is not ("submitted" or "approved" or "rejected")) return Fail<ExpensePage>(AdminError.Invalid, "Unknown status.");
        var query = q with { Skip = Math.Max(0, q.Skip), Take = Math.Clamp(q.Take, 1, 100), RepId = who.CanManage ? q.RepId : null };
        return AdminResult<ExpensePage>.Ok(await store.ListAsync(query, FilterOf(who), ct));
    }

    public async Task<AdminResult<ExpenseView>> GetAsync(Guid id, TargetCaller who, CancellationToken ct = default)
    {
        var v = await store.GetAsync(id, ct);
        return v is null || !await SeesAsync(v, who, ct) ? Fail<ExpenseView>(AdminError.NotFound, "Claim not found.") : AdminResult<ExpenseView>.Ok(v);
    }

    public async Task<AdminResult<ExpenseView>> DecideAsync(Guid id, DecideExpenseRequest d, TargetCaller who, string? ip, CancellationToken ct = default)
    {
        if (!who.CanManage) return Fail<ExpenseView>(AdminError.Forbidden, "Only a manager decides a claim.");
        var reason = Blank(d.Reason);
        if (!d.Approve && reason is null) return Fail<ExpenseView>(AdminError.Invalid, "A reason is required to reject.");
        if ((reason?.Length ?? 0) > MaxReason) return Fail<ExpenseView>(AdminError.Invalid, $"The reason is limited to {MaxReason} characters.");
        var v = await store.GetAsync(id, ct);
        if (v is null || !await SeesAsync(v, who, ct)) return Fail<ExpenseView>(AdminError.NotFound, "Claim not found.");
        if (v.RepId == who.UserId) return Fail<ExpenseView>(AdminError.Forbidden, "You cannot decide your own claim.");
        var audit = new AuditRecord(who.UserId, d.Approve ? "expense.approve" : "expense.reject", "expense_claim", id.ToString(), AfterJson: Json(new { reason }), Ip: ip);
        return await store.DecideAsync(id, d.Approve, who.UserId, d.Approve ? null : reason, audit, ct) switch
        {
            ExpenseOutcome.NotFound => Fail<ExpenseView>(AdminError.NotFound, "Claim not found."),
            ExpenseOutcome.NotSubmitted => Fail<ExpenseView>(AdminError.Conflict, "That claim was already decided."),
            _ => AdminResult<ExpenseView>.Ok((await store.GetAsync(id, ct))!)
        };
    }
}
