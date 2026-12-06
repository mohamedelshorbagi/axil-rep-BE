using System.Globalization;
using System.Text.Json;
using AxilRep.Application.Admin;
using AxilRep.Application.Orders;

namespace AxilRep.Application.Marketing;

/// <summary>Marketing requests, approval, spend and ROI. A rep works on their own requests; a manager decides and reads reports inside their geographic scope. Scope is applied here on every call.</summary>
public sealed class MarketingService(IMarketingStore store)
{
    public const int MaxActivity = 200, MaxDetails = 1000, MaxReason = 500, MaxNote = 500, MaxUploadRows = 5000, MaxMonths = 36;
    public const decimal MaxAmount = 100_000_000m;
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static AdminResult<T> Fail<T>(AdminError e, string m) => AdminResult<T>.Fail(e, m);
    private static string Json(object o) => JsonSerializer.Serialize(o, Web);
    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    private static bool Money(decimal v) => v > 0 && v <= MaxAmount && decimal.Round(v, 2) == v;

    private static IReadOnlyList<Guid>? AreasOf(MarketingCaller who) => OrderDeskService.AreasOf(new DeskCaller(who.UserId, who.Scopes));
    private static bool Sees(MarketingRequestView r, MarketingCaller who) => who.CanManage ? OrderDeskService.InScope(r.DoctorAreaId, who.Scopes) : r.RepId == who.UserId;
    private static MarketingFilter FilterOf(MarketingCaller who) => who.CanManage ? new(null, AreasOf(who)) : new(who.UserId, null);

    public async Task<AdminResult<MarketingRequestView>> CreateAsync(MarketingRequestInput i, MarketingCaller who, string? ip, CancellationToken ct = default)
    {
        var activity = Blank(i.Activity);
        if (activity is null || activity.Length > MaxActivity) return Fail<MarketingRequestView>(AdminError.Invalid, "Activity is required (up to 200 characters).");
        if ((i.Details?.Length ?? 0) > MaxDetails) return Fail<MarketingRequestView>(AdminError.Invalid, $"Details are limited to {MaxDetails} characters.");
        if (!Money(i.RequestedAmount)) return Fail<MarketingRequestView>(AdminError.Invalid, "Amount must be above zero with at most two decimals.");
        var d = await store.GetDoctorAsync(i.DoctorId, ct);
        // a rep asks only for their own doctors
        if (d is null || !d.Active || d.RepId != who.UserId) return Fail<MarketingRequestView>(AdminError.NotFound, "Doctor not found.");
        var n = i with { Activity = activity, Details = Blank(i.Details) };
        var id = await store.CreateRequestAsync(who.UserId, n, new AuditRecord(who.UserId, "marketing.request", "marketing_request", null, AfterJson: Json(n), Ip: ip), ct);
        return AdminResult<MarketingRequestView>.Ok((await store.GetRequestAsync(id, ct))!);
    }

    public async Task<AdminResult<MarketingPage>> ListAsync(MarketingQuery q, MarketingCaller who, CancellationToken ct = default)
    {
        if (q.Status is not null && q.Status is not (MarketingStatus.Pending or MarketingStatus.Approved or MarketingStatus.Rejected or MarketingStatus.Cancelled))
            return Fail<MarketingPage>(AdminError.Invalid, "Unknown status.");
        var query = q with { Skip = Math.Max(0, q.Skip), Take = Math.Clamp(q.Take, 1, 100), RepId = who.CanManage ? q.RepId : null };
        return AdminResult<MarketingPage>.Ok(await store.ListRequestsAsync(query, FilterOf(who), ct));
    }

    private async Task<(MarketingRequestView? R, AdminResult<T>? Failure)> LoadAsync<T>(Guid id, MarketingCaller who, CancellationToken ct)
    {
        var r = await store.GetRequestAsync(id, ct);
        return r is null || !Sees(r, who) ? (null, Fail<T>(AdminError.NotFound, "Request not found.")) : (r, null);
    }

    public async Task<AdminResult<MarketingRequestView>> GetAsync(Guid id, MarketingCaller who, CancellationToken ct = default)
    {
        var (r, f) = await LoadAsync<MarketingRequestView>(id, who, ct);
        return f ?? AdminResult<MarketingRequestView>.Ok(r!);
    }

    public async Task<AdminResult<MarketingRequestView>> DecideAsync(Guid id, DecideRequest d, MarketingCaller who, string? ip, CancellationToken ct = default)
    {
        if (!who.CanManage) return Fail<MarketingRequestView>(AdminError.Forbidden, "Only a manager can decide a request.");
        var reason = Blank(d.Reason);
        if (!d.Approve && reason is null) return Fail<MarketingRequestView>(AdminError.Invalid, "A reason is required to reject.");
        if ((reason?.Length ?? 0) > MaxReason) return Fail<MarketingRequestView>(AdminError.Invalid, $"The reason is limited to {MaxReason} characters.");
        var (_, f) = await LoadAsync<MarketingRequestView>(id, who, ct);
        if (f is not null) return f;
        var audit = new AuditRecord(who.UserId, d.Approve ? "marketing.approve" : "marketing.reject", "marketing_request", id.ToString(), AfterJson: Json(new { reason }), Ip: ip);
        return await store.DecideAsync(id, d.Approve, who.UserId, d.Approve ? null : reason, audit, ct) switch
        {
            DecideOutcome.NotFound => Fail<MarketingRequestView>(AdminError.NotFound, "Request not found."),
            DecideOutcome.NotPending => Fail<MarketingRequestView>(AdminError.Conflict, "That request was already decided."),
            _ => AdminResult<MarketingRequestView>.Ok((await store.GetRequestAsync(id, ct))!)
        };
    }

    public async Task<AdminResult<MarketingRequestView>> CancelAsync(Guid id, MarketingCaller who, string? ip, CancellationToken ct = default)
    {
        var (r, f) = await LoadAsync<MarketingRequestView>(id, who, ct);
        if (f is not null) return f;
        if (r!.RepId != who.UserId) return Fail<MarketingRequestView>(AdminError.Forbidden, "Only the rep who asked can cancel.");
        return await store.CancelAsync(id, new AuditRecord(who.UserId, "marketing.cancel", "marketing_request", id.ToString(), Ip: ip), ct) switch
        {
            DecideOutcome.NotFound => Fail<MarketingRequestView>(AdminError.NotFound, "Request not found."),
            DecideOutcome.NotPending => Fail<MarketingRequestView>(AdminError.Conflict, "Only a pending request can be cancelled."),
            _ => AdminResult<MarketingRequestView>.Ok((await store.GetRequestAsync(id, ct))!)
        };
    }

    public async Task<AdminResult<MarketingRequestView>> AddSpendAsync(Guid id, SpendInput s, MarketingCaller who, string? ip, CancellationToken ct = default)
    {
        if (!Money(s.Amount)) return Fail<MarketingRequestView>(AdminError.Invalid, "Amount must be above zero with at most two decimals.");
        if ((s.Note?.Length ?? 0) > MaxNote) return Fail<MarketingRequestView>(AdminError.Invalid, $"The note is limited to {MaxNote} characters.");
        var (r, f) = await LoadAsync<MarketingRequestView>(id, who, ct);
        if (f is not null) return f;
        if (r!.RepId != who.UserId) return Fail<MarketingRequestView>(AdminError.Forbidden, "Only the rep who asked records the spend.");
        if (r.Status != MarketingStatus.Approved) return Fail<MarketingRequestView>(AdminError.Conflict, "Spend can be recorded only on an approved request.");
        var n = s with { Note = Blank(s.Note) };
        if (!await store.AddSpendAsync(id, n, who.UserId, new AuditRecord(who.UserId, "marketing.spend", "marketing_request", id.ToString(), AfterJson: Json(n), Ip: ip), ct))
            return Fail<MarketingRequestView>(AdminError.Conflict, "Spend can be recorded only on an approved request.");
        return AdminResult<MarketingRequestView>.Ok((await store.GetRequestAsync(id, ct))!);
    }

    public async Task<AdminResult<IReadOnlyList<SpendView>>> SpendsAsync(Guid id, MarketingCaller who, CancellationToken ct = default)
    {
        var (_, f) = await LoadAsync<IReadOnlyList<SpendView>>(id, who, ct);
        return f ?? AdminResult<IReadOnlyList<SpendView>>.Ok(await store.SpendsAsync(id, ct));
    }

    // ---- monthly sales of linked pharmacies (manager upload with a validated preview) ----

    public static bool TryMonth(string? s, out DateOnly month)
    {
        month = default;
        if (string.IsNullOrWhiteSpace(s)) return false;
        var t = s.Trim();
        if (t.Length == 10 && DateOnly.TryParseExact(t, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && d.Day == 1) { month = d; return true; }
        return t.Length == 7 && DateOnly.TryParseExact(t + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out month);
    }

    public async Task<AdminResult<SalesPreview>> PreviewSalesAsync(IReadOnlyList<SalesUploadRow> rows, MarketingCaller who, CancellationToken ct = default)
    {
        if (!who.CanManage) return Fail<SalesPreview>(AdminError.Forbidden, "Only a manager uploads sales.");
        if (rows.Count == 0) return Fail<SalesPreview>(AdminError.Invalid, "The file has no rows.");
        if (rows.Count > MaxUploadRows) return Fail<SalesPreview>(AdminError.Invalid, $"At most {MaxUploadRows} rows per upload.");
        var codes = rows.Select(r => r.PharmacyCode?.Trim()).Where(c => !string.IsNullOrEmpty(c)).Distinct(StringComparer.OrdinalIgnoreCase).Select(c => c!).ToList();
        var known = new Dictionary<string, PharmacyCodeRef>(await store.ResolvePharmaciesAsync(codes, ct), StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<(string, DateOnly)>();
        var list = new List<SalesPreviewRow>();
        for (var i = 0; i < rows.Count; i++)
        {
            var r = rows[i]; var code = r.PharmacyCode?.Trim();
            string? err = null; DateOnly? month = null; Guid? pid = null;
            if (string.IsNullOrEmpty(code)) err = "Pharmacy code is missing.";
            else if (!known.TryGetValue(code, out var p) || !OrderDeskService.InScope(p.AreaId, who.Scopes)) err = "Pharmacy not found.";
            else pid = p.Id;
            if (err is null)
            {
                if (!TryMonth(r.Month, out var m)) err = "Month must look like 2026-11.";
                else if (r.Amount is null || r.Amount < 0 || r.Amount > 1_000_000_000_000m || decimal.Round(r.Amount.Value, 2) != r.Amount) err = "Amount must be zero or more with at most two decimals.";
                else if (!seen.Add((code!.ToLowerInvariant(), m))) err = "The same pharmacy and month appear twice in the file.";
                else month = m;
            }
            list.Add(new SalesPreviewRow(i + 1, code, month, r.Amount, pid, err));
        }
        return AdminResult<SalesPreview>.Ok(new SalesPreview(list, list.Count(x => x.Error is null), list.Count(x => x.Error is not null)));
    }

    /// <summary>Saves the upload only when every row is valid; a month already stored for a pharmacy is replaced (the audit log keeps the upload).</summary>
    public async Task<AdminResult<int>> ImportSalesAsync(IReadOnlyList<SalesUploadRow> rows, MarketingCaller who, string? ip, CancellationToken ct = default)
    {
        var pv = await PreviewSalesAsync(rows, who, ct);
        if (!pv.Succeeded) return Fail<int>(pv.Error!.Value, pv.Message!);
        if (pv.Value!.Invalid > 0) return Fail<int>(AdminError.Invalid, $"{pv.Value.Invalid} row(s) have errors; fix them and upload again.");
        var import = pv.Value.Rows.Select(r => new SalesImportRow(r.PharmacyId!.Value, r.Month!.Value, r.Amount!.Value)).ToList();
        var n = await store.UpsertSalesAsync(import, who.UserId,
            new AuditRecord(who.UserId, "marketing.sales_upload", "linked_pharmacy_sales", null, AfterJson: Json(new { rows = import.Count, from = import.Min(x => x.Month), to = import.Max(x => x.Month) }), Ip: ip), ct);
        return AdminResult<int>.Ok(n);
    }

    // ---- ROI ----

    public async Task<AdminResult<RoiReport>> RoiAsync(string? from, string? to, Guid? repId, MarketingCaller who, CancellationToken ct = default)
    {
        if (!who.CanManage) return Fail<RoiReport>(AdminError.Forbidden, "Only a manager reads the ROI report.");
        if (!TryMonth(from, out var f) || !TryMonth(to, out var t) || t < f) return Fail<RoiReport>(AdminError.Invalid, "Give from and to months like 2026-01, from not after to.");
        var p = RoiCalculator.Period(f, t);
        if ((t.Year - f.Year) * 12 + t.Month - f.Month + 1 > MaxMonths) return Fail<RoiReport>(AdminError.Invalid, $"At most {MaxMonths} months.");
        var data = await store.RoiDataAsync(p, new MarketingFilter(repId, AreasOf(who)), ct);

        var doctors = data.Doctors.Select(d => RoiCalculator.Line(d.DoctorId, d.DoctorName, d.Cost, d.CurrentSales, d.PreviousSales)).OrderBy(l => l.Name).ThenBy(l => l.Id).ToList();
        // a rep's sales count each pharmacy once even when it is linked to several of their doctors; the total counts a pharmacy once across reps
        var reps = data.Pharmacies.GroupBy(x => (x.RepId, x.RepName)).Select(g =>
        {
            var cost = data.Doctors.Where(d => d.RepId == g.Key.RepId).Sum(d => d.Cost);
            return RoiCalculator.Line(g.Key.RepId, g.Key.RepName, cost, g.Sum(x => x.CurrentSales), g.Sum(x => x.PreviousSales));
        }).OrderBy(l => l.Name).ThenBy(l => l.Id).ToList();
        var once = data.Pharmacies.GroupBy(x => x.PharmacyId).Select(g => g.First()).ToList();
        var total = RoiCalculator.Line(Guid.Empty, "Total", data.Doctors.Sum(d => d.Cost), once.Sum(x => x.CurrentSales), once.Sum(x => x.PreviousSales));
        string M(DateOnly d) => d.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        return AdminResult<RoiReport>.Ok(new RoiReport(M(p.From), M(p.To), M(p.PrevFrom), M(p.PrevTo), doctors, reps, total));
    }
}
