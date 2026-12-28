using System.Globalization;
using System.Text.Json;
using AxilRep.Application.Admin;
using AxilRep.Application.Config;
using AxilRep.Application.Orders;

namespace AxilRep.Application.Plans;

/// <summary>
/// Weekly visit plans. A rep builds a plan for a week from their own doctors and linked pharmacies and sends it; a manager of the rep's area approves it
/// (optionally with changes, which are recorded), or sends it back with a written reason. An approved plan is locked.
/// Checks live here and the database repeats the important ones: only assigned doctors and linked pharmacies, days inside the week, visits only on field days.
/// </summary>
public sealed class PlanService(IPlanStore store, IPlanEvents events, ICompanyConfigStore config, TimeProvider? clock = null)
{
    public const int MaxItemsPerDay = 30, MaxNote = 200, MaxReason = 500, DefaultWeekStart = 7, DefaultReasonMin = 10;
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static AdminResult<T> Fail<T>(AdminError e, string m) => AdminResult<T>.Fail(e, m);
    private static string Json(object o) => JsonSerializer.Serialize(o, Web);
    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    private const string Changed = "A visit of this plan changed in the meantime or two visits clash. Open the plan again";

    private async Task<(int WeekStartDay, int ReasonMin)> SettingsAsync(CancellationToken ct)
    {
        var s = await config.GetSettingsAsync(["planning.week_start_day", "validation.rejection_reason_min_chars"], ct);
        var day = s.TryGetValue("planning.week_start_day", out var d) && int.TryParse(d, out var dn) && dn is >= 1 and <= 7 ? dn : DefaultWeekStart;
        var min = s.TryGetValue("validation.rejection_reason_min_chars", out var m) && int.TryParse(m, out var mn) && mn is >= 1 and <= 200 ? mn : DefaultReasonMin;
        return (day, min);
    }

    private static int IsoDay(DateOnly d) => d.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)d.DayOfWeek;

    private async Task<PlanView> WithStatsAsync(PlanView p, CancellationToken ct)
    {
        var items = p.Days.SelectMany(d => d.Items).Where(i => !i.Cancelled).ToList();
        var classA = await store.ClassADoctorsAsync(p.RepId, ct);
        var stats = new PlanStats(items.Count, items.Where(i => i.DoctorId is not null).Select(i => i.DoctorId).Distinct().Count(), items.Count(i => i.PharmacyId is not null),
            items.Count(i => i.OutsideHours), classA, items.Where(i => i.DoctorId is not null && string.Equals(i.ClassCode, "A", StringComparison.OrdinalIgnoreCase)).Select(i => i.DoctorId).Distinct().Count());
        return p with { Stats = stats };
    }

    // ---- who sees what -------------------------------------------------------------------------------------------------------------------------

    private async Task<bool> ReviewsAsync(PlanView p, PlanCaller who, CancellationToken ct)
    {
        if (!who.CanReview) return false;
        // a manager's own plan is seen only from above it; a rep's plan also by the managers of the rep's areas
        if (await store.IsBelowAsync(p.RepId, who.UserId, ct)) return true;
        if (await store.PersonAsync(p.RepId, ct) is { IsFieldManager: true }) return (await store.PersonAsync(who.UserId, ct))?.IsAdmin == true;
        if (who.Scopes.Contains("global")) return true;
        var areas = await store.RepAreasAsync(p.RepId, ct);
        return areas.Any(a => OrderDeskService.InScope(a, who.Scopes));
    }

    // ---- the rep's own plan --------------------------------------------------------------------------------------------------------------------

    public async Task<AdminResult<PlanOptions>> MyOptionsAsync(PlanCaller who, CancellationToken ct = default) =>
        who.CanEdit ? AdminResult<PlanOptions>.Ok(await OptionsAsync(who.UserId, ct)) : Fail<PlanOptions>(AdminError.Forbidden, "You cannot plan visits");

    private async Task<PlanOptions> OptionsAsync(Guid repId, CancellationToken ct) =>
        new(await store.AssignedDoctorsAsync(repId, ct), await store.LinkedPharmaciesAsync(repId, ct), await store.DayTypesAsync(ct));

    public async Task<AdminResult<PlanView>> MineAsync(DateOnly weekStart, PlanCaller who, CancellationToken ct = default)
    {
        if (!who.CanEdit) return Fail<PlanView>(AdminError.Forbidden, "You cannot plan visits");
        var id = await store.FindAsync(who.UserId, weekStart, ct);
        var p = id is null ? null : await store.GetAsync(id.Value, ct);
        return p is null ? Fail<PlanView>(AdminError.NotFound, "No plan for that week") : AdminResult<PlanView>.Ok(await WithStatsAsync(p, ct));
    }

    public async Task<AdminResult<PlanView>> SaveMineAsync(DateOnly weekStart, PlanContent content, PlanCaller who, string? ip, CancellationToken ct = default)
    {
        if (!who.CanEdit) return Fail<PlanView>(AdminError.Forbidden, "You cannot plan visits");
        var (startDay, _) = await SettingsAsync(ct);
        if (IsoDay(weekStart) != startDay) return Fail<PlanView>(AdminError.Invalid, "A plan starts on the first day of the week");
        var rows = await BuildAsync(who.UserId, weekStart, content, ct);
        if (rows.Failure is not null) return Fail<PlanView>(AdminError.Invalid, rows.Failure);
        var (result, planId) = await store.SaveAsync(who.UserId, weekStart, rows.Days!, who.UserId,
            new AuditRecord(who.UserId, "plan.save", "weekly_plan", null, AfterJson: Json(new { weekStart, days = rows.Days!.Count, visits = rows.Days.Sum(d => d.Items.Count) }), Ip: ip), ct);
        if (result == PlanWrite.Refused) return Fail<PlanView>(AdminError.Conflict, Changed);
        if (result == PlanWrite.Locked) return Fail<PlanView>(AdminError.Conflict, "A submitted plan cannot be changed. Wait for the decision");
        return AdminResult<PlanView>.Ok(await WithStatsAsync((await store.GetAsync(planId, ct))!, ct));
    }

    public async Task<AdminResult<PlanView>> SubmitMineAsync(DateOnly weekStart, PlanCaller who, string? ip, CancellationToken ct = default)
    {
        if (!who.CanEdit) return Fail<PlanView>(AdminError.Forbidden, "You cannot plan visits");
        var id = await store.FindAsync(who.UserId, weekStart, ct);
        var p = id is null ? null : await store.GetAsync(id.Value, ct);
        if (p is null) return Fail<PlanView>(AdminError.NotFound, "No plan for that week");
        if (p.Days.Sum(d => d.Items.Count) == 0) return Fail<PlanView>(AdminError.Invalid, "Add at least one visit before sending the plan");
        switch (await store.SubmitAsync(p.Id, who.UserId, new AuditRecord(who.UserId, "plan.submit", "weekly_plan", p.Id.ToString(), Json(new { status = p.Status }), Json(new { status = "submitted" }), ip), ct))
        {
            case PlanWrite.NotFound: return Fail<PlanView>(AdminError.NotFound, "No plan for that week");
            case PlanWrite.WrongStatus or PlanWrite.Locked: return Fail<PlanView>(AdminError.Conflict, "The plan was already sent");
        }
        return AdminResult<PlanView>.Ok(await WithStatsAsync((await store.GetAsync(p.Id, ct))!, ct));
    }

    /// <summary>Three weeks side by side from the given week start (default: this week), each with the rep's plan or none.</summary>
    public async Task<AdminResult<PlanOverview>> OverviewAsync(DateOnly? from, PlanCaller who, CancellationToken ct = default)
    {
        if (!who.CanEdit) return Fail<PlanOverview>(AdminError.Forbidden, "You cannot plan visits");
        var (startDay, _) = await SettingsAsync(ct);
        DateOnly first;
        if (from is { } f)
        {
            if (IsoDay(f) != startDay) return Fail<PlanOverview>(AdminError.Invalid, "A plan starts on the first day of the week");
            first = f;
        }
        else
        {
            first = DateOnly.FromDateTime((clock ?? TimeProvider.System).GetUtcNow().UtcDateTime);
            while (IsoDay(first) != startDay) first = first.AddDays(-1);
        }
        var weeks = new List<PlanWeekView>();
        for (var i = 0; i < 3; i++)
        {
            var week = first.AddDays(7 * i);
            var id = await store.FindAsync(who.UserId, week, ct);
            var plan = id is null ? null : await store.GetAsync(id.Value, ct);
            weeks.Add(new PlanWeekView(week, plan is null ? null : await WithStatsAsync(plan, ct)));
        }
        return AdminResult<PlanOverview>.Ok(new PlanOverview(weeks));
    }

    /// <summary>Copies the rep's plan of another week into this one as a draft (replacing a draft or rejected plan; a submitted or approved one is locked).
    /// Visits whose doctor is no longer assigned, whose pharmacy is no longer linked, or that now fall outside the doctor's hours without a reason are left out and listed.</summary>
    public async Task<AdminResult<CopyWeekResult>> CopyWeekAsync(DateOnly weekStart, DateOnly sourceWeekStart, PlanCaller who, string? ip, CancellationToken ct = default)
    {
        if (!who.CanEdit) return Fail<CopyWeekResult>(AdminError.Forbidden, "You cannot plan visits");
        var (startDay, _) = await SettingsAsync(ct);
        if (IsoDay(weekStart) != startDay || IsoDay(sourceWeekStart) != startDay) return Fail<CopyWeekResult>(AdminError.Invalid, "A plan starts on the first day of the week");
        if (weekStart == sourceWeekStart) return Fail<CopyWeekResult>(AdminError.Invalid, "Choose a different week to copy from");
        var sourceId = await store.FindAsync(who.UserId, sourceWeekStart, ct);
        var source = sourceId is null ? null : await store.GetAsync(sourceId.Value, ct);
        if (source is null) return Fail<CopyWeekResult>(AdminError.NotFound, "There is no plan for the week to copy from");
        if (source.Days.Sum(d => d.Items.Count) == 0 && source.Days.Count == 0) return Fail<CopyWeekResult>(AdminError.Invalid, "That week has nothing to copy");

        var offset = weekStart.DayNumber - sourceWeekStart.DayNumber;
        var doctors = (await store.AssignedDoctorsAsync(who.UserId, ct)).ToDictionary(d => d.Id);
        var pharmacies = (await store.LinkedPharmaciesAsync(who.UserId, ct)).Select(p => p.Id).ToHashSet();
        var skipped = new List<string>(); var days = new List<PlanDayInput>();
        foreach (var d in source.Days)
        {
            var day = d.Day.AddDays(offset); var items = new List<PlanItemInput>();
            foreach (var i in d.Items.Where(x => !x.Cancelled))
            {
                if (i.DoctorId is { } docId)
                {
                    if (!doctors.TryGetValue(docId, out var doc)) { skipped.Add($"{i.Name}: no longer assigned to you"); continue; }
                    if (TimeOnly.TryParseExact(i.Time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) && IsOutside(doc, day, time) && Blank(i.OutsideReason) is null)
                    { skipped.Add($"{i.Name}: now outside the usual visit hours, add it again with a reason"); continue; }
                }
                else if (i.PharmacyId is not { } phId || !pharmacies.Contains(phId)) { skipped.Add($"{i.Name}: no longer linked to your doctors"); continue; }
                items.Add(new PlanItemInput(i.Time, i.DoctorId, i.PharmacyId, i.OutsideReason));
            }
            days.Add(new PlanDayInput(day, d.DayType, d.Note, items));
        }
        var rows = await BuildAsync(who.UserId, weekStart, new PlanContent(days), ct);
        if (rows.Failure is not null) return Fail<CopyWeekResult>(AdminError.Invalid, rows.Failure);
        var (result, planId) = await store.SaveAsync(who.UserId, weekStart, rows.Days!, who.UserId,
            new AuditRecord(who.UserId, "plan.copy_week", "weekly_plan", null, AfterJson: Json(new { weekStart, copiedFrom = sourceWeekStart, visits = rows.Days!.Sum(x => x.Items.Count), skipped = skipped.Count }), Ip: ip), ct);
        if (result == PlanWrite.Refused) return Fail<CopyWeekResult>(AdminError.Conflict, Changed);
        if (result == PlanWrite.Locked) return Fail<CopyWeekResult>(AdminError.Conflict, "A submitted plan cannot be changed. Wait for the decision");
        return AdminResult<CopyWeekResult>.Ok(new CopyWeekResult(await WithStatsAsync((await store.GetAsync(planId, ct))!, ct), skipped));
    }

    // ---- the manager's side --------------------------------------------------------------------------------------------------------------------

    public async Task<AdminResult<PlanPage>> ListAsync(PlanQuery q, PlanCaller who, CancellationToken ct = default)
    {
        if (!who.CanReview && !who.CanEdit) return Fail<PlanPage>(AdminError.Forbidden, "You cannot see plans");
        var filter = who.CanReview
            ? new PlanFilter(null, OrderDeskService.AreasOf(new DeskCaller(who.UserId, who.Scopes)), who.UserId, (await store.PersonAsync(who.UserId, ct))?.IsAdmin == true)
            : new PlanFilter(who.UserId, null);
        var query = q with { Skip = Math.Max(0, q.Skip), Take = Math.Clamp(q.Take, 1, 100), RepId = who.CanReview ? q.RepId : null, Status = Blank(q.Status) };
        if (query.Status is not null && query.Status is not ("draft" or "submitted" or "approved" or "rejected")) return Fail<PlanPage>(AdminError.Invalid, "Unknown status");
        return AdminResult<PlanPage>.Ok(await store.ListAsync(query, filter, ct));
    }

    public async Task<AdminResult<PlanView>> GetAsync(Guid id, PlanCaller who, CancellationToken ct = default)
    {
        var p = await store.GetAsync(id, ct);
        if (p is null || !(await ReviewsAsync(p, who, ct) || (who.CanEdit && p.RepId == who.UserId))) return Fail<PlanView>(AdminError.NotFound, "Plan not found");
        return AdminResult<PlanView>.Ok(await WithStatsAsync(p, ct));
    }

    public async Task<AdminResult<PlanOptions>> OptionsAsync(Guid id, PlanCaller who, CancellationToken ct = default)
    {
        var p = await store.GetAsync(id, ct);
        return p is null || !await ReviewsAsync(p, who, ct) ? Fail<PlanOptions>(AdminError.NotFound, "Plan not found") : AdminResult<PlanOptions>.Ok(await OptionsAsync(p.RepId, ct));
    }

    private async Task<(PlanView? Plan, AdminResult<PlanView>? Failure)> ReviewedAsync(Guid id, PlanCaller who, CancellationToken ct)
    {
        if (!who.CanReview) return (null, Fail<PlanView>(AdminError.Forbidden, "You cannot decide plans"));
        var p = await store.GetAsync(id, ct);
        if (p is null || !await ReviewsAsync(p, who, ct)) return (null, Fail<PlanView>(AdminError.NotFound, "Plan not found"));
        if (p.RepId == who.UserId) return (null, Fail<PlanView>(AdminError.Forbidden, "You cannot decide your own plan"));
        if (await store.PersonAsync(p.RepId, ct) is { IsFieldManager: true } owner && owner.ManagerId != who.UserId)
            return (null, Fail<PlanView>(AdminError.Forbidden, "A manager's plan is decided by their direct manager"));
        if (p.Status != "submitted") return (null, Fail<PlanView>(AdminError.Conflict, "Only a submitted plan can be decided"));
        return (p, null);
    }

    /// <summary>Approves a submitted plan, optionally with the manager's changes (the full new content). What changed is recorded and the rep is told.</summary>
    public async Task<AdminResult<PlanView>> ApproveAsync(Guid id, ApproveRequest r, PlanCaller who, string? ip, CancellationToken ct = default)
    {
        var (p, failure) = await ReviewedAsync(id, who, ct);
        if (failure is not null) return failure;
        IReadOnlyList<PlanDayRow>? replacement = null; string? details = null;
        if (r.Changes?.Days is not null)
        {
            var rows = await BuildAsync(p!.RepId, p.WeekStart, r.Changes, ct);
            if (rows.Failure is not null) return Fail<PlanView>(AdminError.Invalid, rows.Failure);
            var diff = Diff(p, rows.Days!);
            if (diff.Total > 0) { replacement = rows.Days; details = Json(diff); }
        }
        var audit = new AuditRecord(who.UserId, "plan.approve", "weekly_plan", id.ToString(), Json(new { status = "submitted" }), Json(new { status = "approved", changed = replacement is not null }), ip);
        switch (await store.DecideAsync(id, true, who.UserId, null, details, replacement, audit, ct))
        {
            case PlanWrite.NotFound: return Fail<PlanView>(AdminError.NotFound, "Plan not found");
            case PlanWrite.WrongStatus or PlanWrite.Locked: return Fail<PlanView>(AdminError.Conflict, "Only a submitted plan can be decided");
            case PlanWrite.Refused: return Fail<PlanView>(AdminError.Conflict, Changed);
        }
        var done = await WithStatsAsync((await store.GetAsync(id, ct))!, ct);
        await TellAsync(done, true, replacement is not null, ct);
        return AdminResult<PlanView>.Ok(done);
    }

    public async Task<AdminResult<PlanView>> RejectAsync(Guid id, RejectRequest r, PlanCaller who, string? ip, CancellationToken ct = default)
    {
        var (p, failure) = await ReviewedAsync(id, who, ct);
        if (failure is not null) return failure;
        var reason = Blank(r.Reason);
        var (_, min) = await SettingsAsync(ct);
        if (reason is null || reason.Length < min) return Fail<PlanView>(AdminError.Invalid, $"Write the reason for sending the plan back (at least {min} characters)");
        if (reason.Length > MaxReason) return Fail<PlanView>(AdminError.Invalid, $"The reason is limited to {MaxReason} characters");
        var audit = new AuditRecord(who.UserId, "plan.reject", "weekly_plan", id.ToString(), Json(new { status = "submitted" }), Json(new { status = "rejected", reason }), ip);
        switch (await store.DecideAsync(id, false, who.UserId, reason, null, null, audit, ct))
        {
            case PlanWrite.NotFound: return Fail<PlanView>(AdminError.NotFound, "Plan not found");
            case PlanWrite.WrongStatus or PlanWrite.Locked: return Fail<PlanView>(AdminError.Conflict, "Only a submitted plan can be decided");
        }
        var done = await WithStatsAsync((await store.GetAsync(id, ct))!, ct);
        await TellAsync(done, false, false, ct);
        return AdminResult<PlanView>.Ok(done);
    }

    private async Task TellAsync(PlanView plan, bool approved, bool changed, CancellationToken ct)
    {
        try { await events.DecidedAsync(plan, approved, changed, ct); }
        catch (Exception) { /* the decision stands even if the message could not be sent */ }
    }

    // ---- checking a plan's content -------------------------------------------------------------------------------------------------------------

    private sealed record Built(IReadOnlyList<PlanDayRow>? Days, string? Failure);

    private async Task<Built> BuildAsync(Guid repId, DateOnly weekStart, PlanContent content, CancellationToken ct)
    {
        static Built Bad(string m) => new(null, m);
        var days = content.Days ?? [];
        if (days.Count > 7) return Bad("A plan covers at most seven days");
        var types = (await store.DayTypesAsync(ct)).ToDictionary(t => t.Code);
        var doctors = (await store.AssignedDoctorsAsync(repId, ct)).ToDictionary(d => d.Id);
        var pharmacies = (await store.LinkedPharmaciesAsync(repId, ct)).Select(p => p.Id).ToHashSet();
        var rows = new List<PlanDayRow>();
        // a district or area manager cannot be in two visits at once, counting the ones they joined
        var isManager = (await store.PersonAsync(repId, ct))?.IsFieldManager == true;
        var joined = isManager ? (await store.JoinedSlotsAsync(repId, weekStart, ct)).Select(s => (s.Day, s.Time)).ToHashSet() : [];
        foreach (var d in days.OrderBy(d => d.Day))
        {
            if (d.Day < weekStart || d.Day > weekStart.AddDays(6)) return Bad($"{d.Day:yyyy-MM-dd} is outside the plan's week");
            if (rows.Any(r => r.Day == d.Day)) return Bad($"{d.Day:yyyy-MM-dd} appears twice");
            var typeCode = Blank(d.DayType) ?? "field";
            if (!types.TryGetValue(typeCode, out var type)) return Bad($"Unknown day type '{typeCode}'");
            var note = Blank(d.Note);
            if (note is { Length: > MaxNote }) return Bad($"A day note is limited to {MaxNote} characters");
            var items = d.Items ?? [];
            if (items.Count > 0 && !type.AllowsVisits) return Bad($"{d.Day:yyyy-MM-dd} is a {type.NameEn.ToLowerInvariant()} day and takes no visits");
            if (items.Count > MaxItemsPerDay) return Bad($"At most {MaxItemsPerDay} visits a day");
            var seenDoctors = new HashSet<Guid>(); var seenPharmacies = new HashSet<Guid>(); var list = new List<PlanItemRow>();
            var times = new HashSet<string>(StringComparer.Ordinal);
            foreach (var i in items)
            {
                if ((i.DoctorId is null) == (i.PharmacyId is null)) return Bad("Each visit is to a doctor or to a pharmacy");
                if (!TimeOnly.TryParseExact(i.Time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)) return Bad("Visit times are HH:mm");
                if (isManager && (!times.Add(i.Time!) || joined.Contains((d.Day, i.Time!))))
                    return Bad($"You already have a visit on {d.Day:yyyy-MM-dd} at {i.Time}");
                var reason = Blank(i.OutsideReason);
                if (reason is { Length: > MaxReason }) return Bad($"A reason is limited to {MaxReason} characters");
                if (i.DoctorId is { } docId)
                {
                    if (!doctors.TryGetValue(docId, out var doc)) return Bad("A doctor is not assigned to you");
                    if (!seenDoctors.Add(docId)) return Bad($"{doc.Name} is planned twice on {d.Day:yyyy-MM-dd}");
                    var outside = IsOutside(doc, d.Day, time);
                    if (outside && reason is null) return Bad($"Give a reason for visiting {doc.Name} outside the usual hours");
                    list.Add(new PlanItemRow(i.Time!, docId, null, outside, outside ? reason : null));
                }
                else
                {
                    var phId = i.PharmacyId!.Value;
                    if (!pharmacies.Contains(phId)) return Bad("A pharmacy is not linked to your doctors");
                    if (!seenPharmacies.Add(phId)) return Bad($"A pharmacy is planned twice on {d.Day:yyyy-MM-dd}");
                    list.Add(new PlanItemRow(i.Time!, null, phId, false, null));
                }
            }
            rows.Add(new PlanDayRow(d.Day, typeCode, note, list.OrderBy(x => x.Time, StringComparer.Ordinal).ToList()));
        }
        return await KeptVisitsProblemAsync(repId, weekStart, rows, ct) is { } problem ? Bad(problem) : new Built(rows, null);
    }

    /// <summary>A rewrite must keep a visit that was already made, and cannot move a joined visit to a time one of the people on it is taken.</summary>
    private async Task<string?> KeptVisitsProblemAsync(Guid repId, DateOnly weekStart, IReadOnlyList<PlanDayRow> after, CancellationToken ct)
    {
        var id = await store.FindAsync(repId, weekStart, ct);
        var before = id is null ? null : await store.GetAsync(id.Value, ct);
        foreach (var item in before?.Days.SelectMany(d => d.Items).Where(i => !i.Cancelled) ?? [])
        {
            var kept = after.FirstOrDefault(d => d.Day == item.Day)?.Items.FirstOrDefault(i => i.DoctorId == item.DoctorId && i.PharmacyId == item.PharmacyId);
            if (item.Done && (kept is null || kept.Time != item.Time)) return $"The visit to {item.Name} was already made and cannot be changed";
            if (kept is null || kept.Time == item.Time) continue;
            foreach (var p in item.Participants ?? [])
                if (await store.BusyAsync(p.UserId, item.Day, kept.Time, item.Id, ct))
                    return $"{p.Name} joined the visit to {item.Name} and has another visit at {kept.Time}";
        }
        return null;
    }

    /// <summary>A visit is outside the usual hours when the weekday is not one the doctor allows or the time is outside the doctor's window.</summary>
    public static bool IsOutside(PlanDoctor d, DateOnly day, TimeOnly time)
    {
        if (d.VisitDays is { Count: > 0 } days && !days.Contains(IsoDay(day))) return true;
        if (d.VisitFrom is not null && d.VisitTo is not null
            && TimeOnly.TryParseExact(d.VisitFrom, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var from)
            && TimeOnly.TryParseExact(d.VisitTo, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var to))
            return time < from || time > to;
        return false;
    }

    public sealed record PlanDiff(int Added, int Removed, int Moved, int DayTypes) { public int Total => Added + Removed + Moved + DayTypes; }

    /// <summary>What a manager changed: visits added, removed, moved to another time or day, and day types switched.</summary>
    public static PlanDiff Diff(PlanView before, IReadOnlyList<PlanDayRow> after)
    {
        static string Key(Guid? doctor, Guid? pharmacy) => doctor is { } d ? "d" + d : "p" + pharmacy;
        var was = before.Days.SelectMany(d => d.Items.Where(i => !i.Cancelled).Select(i => (Key: Key(i.DoctorId, i.PharmacyId), d.Day, i.Time))).ToDictionary(x => (x.Key, x.Day), x => x.Time);
        var now = after.SelectMany(d => d.Items.Select(i => (Key: Key(i.DoctorId, i.PharmacyId), d.Day, i.Time))).ToDictionary(x => (x.Key, x.Day), x => x.Time);
        var added = now.Keys.Count(k => !was.ContainsKey(k));
        var removed = was.Keys.Count(k => !now.ContainsKey(k));
        var moved = now.Count(k => was.TryGetValue(k.Key, out var t) && t != k.Value);
        var beforeTypes = before.Days.ToDictionary(d => d.Day, d => d.DayType);
        var types = after.Count(d => (beforeTypes.TryGetValue(d.Day, out var t) ? t : "field") != d.DayType)
            + before.Days.Count(d => after.All(a => a.Day != d.Day) && d.DayType != "field");
        return new PlanDiff(added, removed, moved, types);
    }
}
