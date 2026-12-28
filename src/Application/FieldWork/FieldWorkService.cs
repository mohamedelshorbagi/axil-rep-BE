using System.Text.Json;
using AxilRep.Application.Admin;
using AxilRep.Application.Notifications;
using AxilRep.Application.Orders;

namespace AxilRep.Application.FieldWork;

/// <summary>
/// What a rep raises in the field: requests about a doctor (answered by a manager of the rep's area), reminders (own, with a job that notifies them when due), joint visits with a manager
/// (the manager accepts or declines, then marks it done), and the 1 to 5 rating of every product presented in a visit, which a visit needs before it can be completed.
/// </summary>
public sealed class FieldWorkService(IFieldWorkStore store, NotificationService notify, TimeProvider clock)
{
    public const int MaxKind = 100, MaxDetails = 1000, MaxResponse = 1000, MaxReminder = 500, MaxNote = 500, MaxComment = 500, MaxItems = 200;
    private static AdminResult<T> Fail<T>(AdminError e, string m) => AdminResult<T>.Fail(e, m);
    private static string Json(object o) => JsonSerializer.Serialize(o, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private async Task TellAsync(Guid userId, string type, Dictionary<string, string> args, string refType, Guid refId, CancellationToken ct)
    {
        try
        {
            var u = await store.UserAsync(userId, ct);
            if (u is null) return;
            await notify.NotifyAsync(new NotifyRequest(userId, type, args, u.Locale, refType, refId), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { /* a failed notice never undoes the work */ }
    }

    // ---- doctor requests ---------------------------------------------------------------------------------------------------------------

    public async Task<AdminResult<DoctorRequestView>> RaiseAsync(RaiseRequest r, FieldCaller who, string? ip, CancellationToken ct = default)
    {
        if (!who.IsRep) return Fail<DoctorRequestView>(AdminError.Forbidden, "Only a rep raises requests.");
        if (r.ClientRequestId is { } c && await store.RequestByClientIdAsync(c, who.UserId, ct) is { } prior) return AdminResult<DoctorRequestView>.Ok((await store.GetRequestAsync(prior, ct))!);
        var kind = Blank(r.Kind); var details = Blank(r.Details);
        if (kind is null || kind.Length > MaxKind) return Fail<DoctorRequestView>(AdminError.Invalid, $"A kind of up to {MaxKind} characters is required.");
        if ((details?.Length ?? 0) > MaxDetails) return Fail<DoctorRequestView>(AdminError.Invalid, $"Details are limited to {MaxDetails} characters.");
        if (!await store.DoctorAssignedToAsync(who.UserId, r.DoctorId, ct)) return Fail<DoctorRequestView>(AdminError.NotFound, "Doctor not found.");
        if (r.VisitId is { } vid && (await store.VisitAsync(vid, ct))?.RepId != who.UserId) return Fail<DoctorRequestView>(AdminError.NotFound, "Visit not found.");
        var n = r with { Kind = kind, Details = details };
        var id = await store.CreateRequestAsync(who.UserId, n, new AuditRecord(who.UserId, "doctor_request.raise", "doctor_request", null, AfterJson: Json(new { r.DoctorId, kind }), Ip: ip), ct);
        return AdminResult<DoctorRequestView>.Ok((await store.GetRequestAsync(id, ct))!);
    }

    private async Task<bool> SeesRequestAsync(DoctorRequestView v, FieldCaller who, CancellationToken ct)
    {
        if (v.RepId == who.UserId) return true;
        if (!who.CanManageRequests) return false;
        return who.Scopes.Contains("global") || (await store.RepAreasAsync(v.RepId, ct)).Any(a => OrderDeskService.InScope(a, who.Scopes));
    }

    public async Task<AdminResult<RequestPage>> ListRequestsAsync(RequestQuery q, FieldCaller who, CancellationToken ct = default)
    {
        if (q.Status is not null && q.Status is not ("open" or "resolved" or "declined")) return Fail<RequestPage>(AdminError.Invalid, "Unknown status.");
        var query = q with { Skip = Math.Max(0, q.Skip), Take = Math.Clamp(q.Take, 1, 100), RepId = who.CanManageRequests ? q.RepId : null };
        var filter = who.CanManageRequests ? new RequestFilter(OrderDeskService.AreasOf(new DeskCaller(who.UserId, who.Scopes)), null) : new RequestFilter(null, who.UserId);
        return AdminResult<RequestPage>.Ok(await store.ListRequestsAsync(query, filter, ct));
    }

    public async Task<AdminResult<DoctorRequestView>> GetRequestAsync(Guid id, FieldCaller who, CancellationToken ct = default)
    {
        var v = await store.GetRequestAsync(id, ct);
        return v is null || !await SeesRequestAsync(v, who, ct) ? Fail<DoctorRequestView>(AdminError.NotFound, "Request not found.") : AdminResult<DoctorRequestView>.Ok(v);
    }

    public async Task<AdminResult<DoctorRequestView>> ResolveAsync(Guid id, ResolveRequest r, FieldCaller who, string? ip, CancellationToken ct = default)
    {
        if (!who.CanManageRequests) return Fail<DoctorRequestView>(AdminError.Forbidden, "Only a manager answers requests.");
        var response = Blank(r.Response);
        if (!r.Resolve && response is null) return Fail<DoctorRequestView>(AdminError.Invalid, "A reason is required to decline.");
        if ((response?.Length ?? 0) > MaxResponse) return Fail<DoctorRequestView>(AdminError.Invalid, $"The response is limited to {MaxResponse} characters.");
        var v = await store.GetRequestAsync(id, ct);
        if (v is null || !await SeesRequestAsync(v, who, ct)) return Fail<DoctorRequestView>(AdminError.NotFound, "Request not found.");
        var audit = new AuditRecord(who.UserId, r.Resolve ? "doctor_request.resolve" : "doctor_request.decline", "doctor_request", id.ToString(), AfterJson: Json(new { response }), Ip: ip);
        switch (await store.ResolveRequestAsync(id, r.Resolve, who.UserId, response, audit, ct))
        {
            case RequestOutcome.NotFound: return Fail<DoctorRequestView>(AdminError.NotFound, "Request not found.");
            case RequestOutcome.NotOpen: return Fail<DoctorRequestView>(AdminError.Conflict, "That request was already answered.");
        }
        await TellAsync(v.RepId, "request.answered", new() { ["doctor"] = v.DoctorName, ["status"] = r.Resolve ? "resolved" : "declined", ["response"] = response ?? "-" }, "doctor_request", id, ct);
        return AdminResult<DoctorRequestView>.Ok((await store.GetRequestAsync(id, ct))!);
    }

    // ---- reminders ---------------------------------------------------------------------------------------------------------------------

    public async Task<AdminResult<ReminderView>> AddReminderAsync(ReminderInput i, FieldCaller who, CancellationToken ct = default)
    {
        if (i.ClientReminderId is { } c && await store.ReminderByClientIdAsync(c, who.UserId, ct) is { } prior) return AdminResult<ReminderView>.Ok((await store.GetReminderAsync(prior, ct))!);
        var text = Blank(i.Text);
        if (text is null || text.Length > MaxReminder) return Fail<ReminderView>(AdminError.Invalid, $"Text of up to {MaxReminder} characters is required.");
        if (i.RemindAt < clock.GetUtcNow().AddYears(-1) || i.RemindAt > clock.GetUtcNow().AddYears(2)) return Fail<ReminderView>(AdminError.Invalid, "Pick a reminder time within the next two years.");
        if (i.DoctorId is { } d && who.IsRep && !await store.DoctorAssignedToAsync(who.UserId, d, ct)) return Fail<ReminderView>(AdminError.NotFound, "Doctor not found.");
        if (i.VisitId is { } v && (await store.VisitAsync(v, ct))?.RepId != who.UserId) return Fail<ReminderView>(AdminError.NotFound, "Visit not found.");
        var id = await store.CreateReminderAsync(who.UserId, i with { Text = text }, ct);
        return AdminResult<ReminderView>.Ok((await store.GetReminderAsync(id, ct))!);
    }

    public async Task<AdminResult<IReadOnlyList<ReminderView>>> RemindersAsync(DateTimeOffset? from, DateTimeOffset? to, bool includeDone, FieldCaller who, CancellationToken ct = default) =>
        AdminResult<IReadOnlyList<ReminderView>>.Ok(await store.RemindersAsync(who.UserId, from, to, includeDone, ct));

    public async Task<AdminResult<bool>> CompleteReminderAsync(Guid id, FieldCaller who, CancellationToken ct = default) =>
        await store.MarkReminderDoneAsync(id, who.UserId, ct) ? AdminResult<bool>.Ok(true) : Fail<bool>(AdminError.NotFound, "Reminder not found.");

    public async Task<AdminResult<bool>> DeleteReminderAsync(Guid id, FieldCaller who, CancellationToken ct = default) =>
        await store.DeleteReminderAsync(id, who.UserId, ct) ? AdminResult<bool>.Ok(true) : Fail<bool>(AdminError.NotFound, "Reminder not found.");

    /// <summary>The job: notifies each due reminder once (a scheduler, or the manager's button, calls it).</summary>
    public async Task<AdminResult<NotifyDueResult>> NotifyDueAsync(FieldCaller? who, CancellationToken ct = default)
    {
        if (who is { CanManageRequests: false }) return Fail<NotifyDueResult>(AdminError.Forbidden, "Only a manager runs the reminders.");
        int ok = 0, failed = 0;
        foreach (var d in await store.DueRemindersAsync(clock.GetUtcNow(), 500, ct))
        {
            try
            {
                if (!await store.MarkReminderNotifiedAsync(d.Id, clock.GetUtcNow(), ct)) continue;   // another run took it
                await notify.NotifyAsync(new NotifyRequest(d.UserId, "reminder.due", new Dictionary<string, string> { ["text"] = d.Text }, d.Locale, "reminder", d.Id), ct);
                ok++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { failed++; }
        }
        return AdminResult<NotifyDueResult>.Ok(new(ok, failed));
    }

    // ---- joint visits ------------------------------------------------------------------------------------------------------------------

    public async Task<AdminResult<JointVisitView>> RequestJointAsync(JointVisitInput i, FieldCaller who, string? ip, CancellationToken ct = default)
    {
        if (!who.IsRep) return Fail<JointVisitView>(AdminError.Forbidden, "Only a rep asks a manager to join a visit.");
        if ((i.PlanItemId is null) == (i.VisitId is null)) return Fail<JointVisitView>(AdminError.Invalid, "Name either a planned visit or a visit.");
        var note = Blank(i.Note);
        if ((note?.Length ?? 0) > MaxNote) return Fail<JointVisitView>(AdminError.Invalid, $"The note is limited to {MaxNote} characters.");
        if (i.ManagerId == who.UserId) return Fail<JointVisitView>(AdminError.Invalid, "Pick a manager other than yourself.");
        var m = await store.UserAsync(i.ManagerId, ct);
        if (m is null || !m.Active) return Fail<JointVisitView>(AdminError.NotFound, "Manager not found.");
        if (!await store.IsBelowAsync(who.UserId, i.ManagerId, ct)) return Fail<JointVisitView>(AdminError.Invalid, "Pick a manager above you.");
        if (i.PlanItemId is { } p && !await store.PlanItemOwnedAsync(who.UserId, p, ct)) return Fail<JointVisitView>(AdminError.NotFound, "Planned visit not found.");
        if (i.VisitId is { } v && (await store.VisitAsync(v, ct))?.RepId != who.UserId) return Fail<JointVisitView>(AdminError.NotFound, "Visit not found.");
        var id = await store.CreateJointAsync(who.UserId, i with { Note = note }, new AuditRecord(who.UserId, "joint_visit.request", "joint_visit", null, AfterJson: Json(new { i.ManagerId, i.PlanItemId, i.VisitId }), Ip: ip), ct);
        if (id is null) return Fail<JointVisitView>(AdminError.Conflict, "That manager was already asked to join this visit.");
        await TellAsync(i.ManagerId, "joint_visit.requested", new() { ["rep"] = (await store.UserAsync(who.UserId, ct))?.Name ?? "-" }, "joint_visit", id.Value, ct);
        return AdminResult<JointVisitView>.Ok((await store.GetJointAsync(id.Value, ct))!);
    }

    public async Task<AdminResult<IReadOnlyList<JointVisitView>>> ListJointAsync(string? status, bool asManager, FieldCaller who, CancellationToken ct = default)
    {
        if (status is not null && status is not ("requested" or "accepted" or "declined" or "done")) return Fail<IReadOnlyList<JointVisitView>>(AdminError.Invalid, "Unknown status.");
        if (asManager && !who.CanDecideJoint) return Fail<IReadOnlyList<JointVisitView>>(AdminError.Forbidden, "Only a manager lists the visits they were asked to join.");
        return AdminResult<IReadOnlyList<JointVisitView>>.Ok(await store.ListJointAsync(who.UserId, asManager, status, ct));
    }

    public async Task<AdminResult<JointVisitView>> DecideJointAsync(Guid id, DecideJointRequest d, FieldCaller who, string? ip, CancellationToken ct = default) =>
        await MoveJointAsync(id, who, d.Accept ? "requested" : "requested", d.Accept ? "accepted" : "declined", d.Accept ? "joint_visit.accept" : "joint_visit.decline", ip, ct);

    public Task<AdminResult<JointVisitView>> FinishJointAsync(Guid id, FieldCaller who, string? ip, CancellationToken ct = default) =>
        MoveJointAsync(id, who, "accepted", "done", "joint_visit.done", ip, ct);

    private async Task<AdminResult<JointVisitView>> MoveJointAsync(Guid id, FieldCaller who, string from, string to, string action, string? ip, CancellationToken ct)
    {
        if (!who.CanDecideJoint) return Fail<JointVisitView>(AdminError.Forbidden, "Only a manager answers a joint visit.");
        var j = await store.GetJointAsync(id, ct);
        if (j is null || j.ManagerId != who.UserId) return Fail<JointVisitView>(AdminError.NotFound, "Joint visit not found.");
        switch (await store.SetJointStatusAsync(id, from, to, new AuditRecord(who.UserId, action, "joint_visit", id.ToString(), Ip: ip), ct))
        {
            case JointOutcome.NotFound: return Fail<JointVisitView>(AdminError.NotFound, "Joint visit not found.");
            case JointOutcome.WrongStatus: return Fail<JointVisitView>(AdminError.Conflict, $"A {j.Status} joint visit cannot become {to}.");
            case JointOutcome.Refused: return Fail<JointVisitView>(AdminError.Conflict, "You cannot join this visit: it may be full, completed or cancelled, or you have another visit at that time.");
        }
        await TellAsync(j.RequestedBy, "joint_visit.answered", new() { ["manager"] = j.ManagerName, ["status"] = to }, "joint_visit", id, ct);
        // a manager already on the visit hears that another person joined it
        if (to == "accepted")
            foreach (var other in await store.OthersOnVisitAsync(id, who.UserId, ct))
                if (other.Id != j.RequestedBy)
                    await TellAsync(other.Id, "joint_visit.also_joined", new() { ["manager"] = j.ManagerName, ["owner"] = j.RequestedByName }, "joint_visit", id, ct);
        return AdminResult<JointVisitView>.Ok((await store.GetJointAsync(id, ct))!);
    }

    /// <summary>The web app's names (pending, confirmed) next to the stored ones (requested, accepted).</summary>
    public static string? JointStatusFilter(string? status) => Blank(status)?.ToLowerInvariant() switch
    {
        null => null, "pending" or "requested" => "requested", "confirmed" or "accepted" => "accepted", "declined" => "declined", "done" => "done", _ => "?"
    };

    /// <summary>The joint visits the caller was asked to join, open ones first, one page at a time (the web app's manager screen).</summary>
    public async Task<AdminResult<JointDeskPage>> JointDeskAsync(string? status, int skip, int take, FieldCaller who, CancellationToken ct = default)
    {
        if (!who.CanDecideJoint) return Fail<JointDeskPage>(AdminError.Forbidden, "Only a manager lists the visits they were asked to join.");
        var s = JointStatusFilter(status);
        if (s == "?") return Fail<JointDeskPage>(AdminError.Invalid, "Unknown status.");
        return AdminResult<JointDeskPage>.Ok(await store.JointDeskAsync(who.UserId, s, Math.Max(0, skip), Math.Clamp(take, 1, 100), ct));
    }

    /// <summary>The manager agrees to join (at the proposed time when they proposed one). Only the manager who was asked, only while it is open.</summary>
    public async Task<AdminResult<JointDeskItem>> ConfirmJointAsync(Guid id, FieldCaller who, string? ip, CancellationToken ct = default)
    {
        var moved = await MoveJointAsync(id, who, "requested", "accepted", "joint_visit.confirm", ip, ct);
        return moved.Succeeded ? AdminResult<JointDeskItem>.Ok((await store.JointDeskItemAsync(id, ct))!) : Fail<JointDeskItem>(moved.Error!.Value, moved.Message!);
    }

    /// <summary>The manager offers another time. The request stays open until the manager confirms it; a new proposal replaces the previous one.</summary>
    public async Task<AdminResult<JointDeskItem>> ProposeJointAsync(Guid id, ProposeJointRequest r, FieldCaller who, string? ip, CancellationToken ct = default)
    {
        if (!who.CanDecideJoint) return Fail<JointDeskItem>(AdminError.Forbidden, "Only a manager answers a joint visit.");
        if (r.At is not { } at) return Fail<JointDeskItem>(AdminError.Invalid, "Give the time you propose.");
        if (at <= clock.GetUtcNow()) return Fail<JointDeskItem>(AdminError.Invalid, "The proposed time must be in the future.");
        var j = await store.GetJointAsync(id, ct);
        if (j is null || j.ManagerId != who.UserId) return Fail<JointDeskItem>(AdminError.NotFound, "Joint visit not found.");
        switch (await store.ProposeJointAsync(id, at, new AuditRecord(who.UserId, "joint_visit.propose", "joint_visit", id.ToString(), AfterJson: Json(new { proposedFor = at }), Ip: ip), ct))
        {
            case JointOutcome.NotFound: return Fail<JointDeskItem>(AdminError.NotFound, "Joint visit not found.");
            case JointOutcome.WrongStatus: return Fail<JointDeskItem>(AdminError.Conflict, $"A {j.Status} joint visit cannot get a new time.");
        }
        await TellAsync(j.RequestedBy, "joint_visit.proposed", new() { ["manager"] = j.ManagerName, ["at"] = at.ToString("yyyy-MM-dd HH:mm 'UTC'") }, "joint_visit", id, ct);
        return AdminResult<JointDeskItem>.Ok((await store.JointDeskItemAsync(id, ct))!);
    }

    // ---- visit ratings -----------------------------------------------------------------------------------------------------------------

    private async Task<AdminResult<VisitRef>> OwnVisitAsync(Guid visitId, FieldCaller who, CancellationToken ct)
    {
        var v = await store.VisitAsync(visitId, ct);
        return v is null || v.RepId != who.UserId ? Fail<VisitRef>(AdminError.NotFound, "Visit not found.") : AdminResult<VisitRef>.Ok(v);
    }

    /// <summary>The rating of each product presented in the visit (the products whose samples were handed over). A visit can be completed only when none is missing.</summary>
    public async Task<AdminResult<RatingStatus>> RatingStatusAsync(Guid visitId, FieldCaller who, CancellationToken ct = default)
    {
        var v = await OwnVisitAsync(visitId, who, ct);
        return v.Succeeded ? AdminResult<RatingStatus>.Ok(await StatusAsync(visitId, ct)) : Fail<RatingStatus>(v.Error!.Value, v.Message!);
    }

    /// <summary>Used when a visit is completed: the visit is refused while a presented product has no rating.</summary>
    public async Task<RatingStatus> CheckCompletableAsync(Guid visitId, CancellationToken ct = default) => await StatusAsync(visitId, ct);

    private async Task<RatingStatus> StatusAsync(Guid visitId, CancellationToken ct)
    {
        var ratings = await store.RatingsAsync(visitId, ct); var presented = await store.PresentedProductsAsync(visitId, ct);
        var missing = presented.Where(p => ratings.All(r => r.ProductId != p)).ToList();
        return new RatingStatus(visitId, ratings, missing, missing.Count == 0);
    }

    public async Task<AdminResult<RatingStatus>> SetRatingsAsync(Guid visitId, SetRatingsRequest r, FieldCaller who, string? ip, CancellationToken ct = default)
    {
        var items = r.Items ?? [];
        if (items.Count == 0 || items.Count > MaxItems) return Fail<RatingStatus>(AdminError.Invalid, $"Send from 1 to {MaxItems} ratings.");
        if (items.Any(i => i.Rating is < 1 or > 5)) return Fail<RatingStatus>(AdminError.Invalid, "A rating is from 1 to 5 stars.");
        if (items.Select(i => i.ProductId).Distinct().Count() != items.Count) return Fail<RatingStatus>(AdminError.Invalid, "A product appears twice.");
        if (items.Any(i => (i.Comment?.Trim().Length ?? 0) > MaxComment)) return Fail<RatingStatus>(AdminError.Invalid, $"A comment is limited to {MaxComment} characters.");
        var v = await OwnVisitAsync(visitId, who, ct);
        if (!v.Succeeded) return Fail<RatingStatus>(v.Error!.Value, v.Message!);
        if (v.Value!.Status == "completed") return Fail<RatingStatus>(AdminError.Conflict, "The visit is completed; ratings are locked.");
        if (await store.CountProductsAsync(items.Select(i => i.ProductId).ToList(), ct) != items.Count) return Fail<RatingStatus>(AdminError.Invalid, "Unknown product.");
        var clean = items.Select(i => i with { Comment = Blank(i.Comment) }).ToList();
        if (!await store.SetRatingsAsync(visitId, clean, new AuditRecord(who.UserId, "visit.ratings", "visit", visitId.ToString(), AfterJson: Json(new { ratings = clean.Count }), Ip: ip), ct))
            return Fail<RatingStatus>(AdminError.Conflict, "The visit is completed; ratings are locked.");
        return AdminResult<RatingStatus>.Ok(await StatusAsync(visitId, ct));
    }
}
