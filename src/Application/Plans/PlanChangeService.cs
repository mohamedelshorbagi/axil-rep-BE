using System.Globalization;
using System.Text.Json;
using AxilRep.Application.Admin;
using AxilRep.Application.Notifications;

namespace AxilRep.Application.Plans;

public sealed record MoveVisitRequest(DateOnly Day, string? Time, string? Reason);
public sealed record CancelVisitRequest(string? Reason);

/// <summary>What a move or cancel needs to know about the plan: its week, who approved it and the day types it has.</summary>
public sealed record PlanChangeContext(DateOnly WeekStart, Guid? ApprovedBy, string? DayType, bool DayAllowsVisits, bool SamePlaceThatDay);

public interface IPlanChangeStore
{
    /// <summary>The plan around one visit, and what the new day holds.</summary>
    Task<PlanChangeContext> ContextAsync(Guid itemId, DateOnly newDay, CancellationToken ct = default);
    Task<JoinWrite> MoveAsync(Guid itemId, Guid planId, DateOnly day, string time, bool outsideHours, string reason, Guid by, AuditRecord audit, CancellationToken ct = default);
    Task<JoinWrite> CancelAsync(Guid itemId, Guid planId, string reason, Guid by, AuditRecord audit, CancellationToken ct = default);
}

public interface IPlanChangeEvents
{
    /// <summary>Tells the people on the visit and whoever approved the plan.</summary>
    Task ChangedAsync(PlannedVisit before, bool cancelled, DateOnly day, string time, string reason, Guid? approvedBy, CancellationToken ct = default);
}

/// <summary>The owner moves or cancels one visit of a sent or approved plan, giving a reason. The people on it follow; no new approval is needed.</summary>
public sealed class PlanChangeService(IJoinStore joins, IPlanChangeStore changes, IPlanStore plans, IPlanChangeEvents events)
{
    public const int MaxReason = 500;
    private static AdminResult<T> Fail<T>(AdminError e, string m) => AdminResult<T>.Fail(e, m);
    private static string Json(object o) => JsonSerializer.Serialize(o, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private async Task<(PlannedVisit? Visit, string Reason, AdminResult<PlannedVisit>? Failure)> OwnAsync(Guid itemId, string? reason, PlanCaller who, CancellationToken ct)
    {
        (PlannedVisit?, string, AdminResult<PlannedVisit>?) Bad(AdminError e, string m) => (null, "", Fail<PlannedVisit>(e, m));
        if (!who.CanEdit) return Bad(AdminError.Forbidden, "You cannot plan visits");
        var why = reason?.Trim() ?? "";
        if (why.Length == 0) return Bad(AdminError.Invalid, "Give the reason");
        if (why.Length > MaxReason) return Bad(AdminError.Invalid, $"The reason is limited to {MaxReason} characters");
        var v = await joins.ItemAsync(itemId, ct);
        if (v is null || v.OwnerId != who.UserId) return Bad(AdminError.NotFound, "Planned visit not found");
        if (v.PlanStatus is not ("submitted" or "approved")) return Bad(AdminError.Conflict, "Change a draft plan by editing it");
        if (v.Cancelled) return Bad(AdminError.Conflict, "The visit is already cancelled");
        if (v.VisitId is not null) return Bad(AdminError.Conflict, "A visit that was made cannot be moved or cancelled");
        return (v, why, null);
    }

    public async Task<AdminResult<PlannedVisit>> MoveAsync(Guid itemId, MoveVisitRequest r, PlanCaller who, string? ip, CancellationToken ct = default)
    {
        var (v, reason, failure) = await OwnAsync(itemId, r.Reason, who, ct);
        if (failure is not null) return failure;
        if (!TimeOnly.TryParseExact(r.Time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)) return Fail<PlannedVisit>(AdminError.Invalid, "Visit times are HH:mm");
        if (r.Day == v!.Day && r.Time == v.Time) return Fail<PlannedVisit>(AdminError.Invalid, "Choose a different day or time");
        var context = await changes.ContextAsync(itemId, r.Day, ct);
        if (r.Day < context.WeekStart || r.Day > context.WeekStart.AddDays(6)) return Fail<PlannedVisit>(AdminError.Invalid, "A visit moves within its week");
        if (context.DayType is not null && !context.DayAllowsVisits) return Fail<PlannedVisit>(AdminError.Invalid, "That day takes no visits");
        if (context.SamePlaceThatDay) return Fail<PlannedVisit>(AdminError.Conflict, $"{v.Name} is already planned that day");
        var me = await plans.PersonAsync(who.UserId, ct);
        if (me?.IsFieldManager == true && await plans.BusyAsync(who.UserId, r.Day, r.Time!, itemId, ct)) return Fail<PlannedVisit>(AdminError.Conflict, "You already have a visit at that time");
        foreach (var p in v.Participants)
            if (await plans.BusyAsync(p.UserId, r.Day, r.Time!, itemId, ct))
                return Fail<PlannedVisit>(AdminError.Conflict, $"{p.Name} joined this visit and has another visit then");
        var doctor = v.DoctorId is { } d ? (await plans.AssignedDoctorsAsync(who.UserId, ct)).FirstOrDefault(x => x.Id == d) : null;
        var outside = doctor is not null && PlanService.IsOutside(doctor, r.Day, time);
        var write = await changes.MoveAsync(itemId, v.PlanId, r.Day, r.Time!, outside, reason, who.UserId,
            new AuditRecord(who.UserId, "plan.visit_move", "plan_item", itemId.ToString(), Json(new { day = v.Day, time = v.Time }), Json(new { r.Day, r.Time, reason }), ip), ct);
        if (!write.Ok) return Fail<PlannedVisit>(AdminError.Conflict, write.Refused ?? "The visit could not be moved");
        await TellAsync(v, false, r.Day, r.Time!, reason, context.ApprovedBy, ct);
        return AdminResult<PlannedVisit>.Ok((await joins.ItemAsync(itemId, ct))!);
    }

    public async Task<AdminResult<PlannedVisit>> CancelAsync(Guid itemId, CancelVisitRequest r, PlanCaller who, string? ip, CancellationToken ct = default)
    {
        var (v, reason, failure) = await OwnAsync(itemId, r.Reason, who, ct);
        if (failure is not null) return failure;
        var context = await changes.ContextAsync(itemId, v!.Day, ct);
        var write = await changes.CancelAsync(itemId, v.PlanId, reason, who.UserId,
            new AuditRecord(who.UserId, "plan.visit_cancel", "plan_item", itemId.ToString(), AfterJson: Json(new { reason }), Ip: ip), ct);
        if (!write.Ok) return Fail<PlannedVisit>(AdminError.Conflict, write.Refused ?? "The visit could not be cancelled");
        await TellAsync(v, true, v.Day, v.Time, reason, context.ApprovedBy, ct);
        return AdminResult<PlannedVisit>.Ok((await joins.ItemAsync(itemId, ct))!);
    }

    private async Task TellAsync(PlannedVisit v, bool cancelled, DateOnly day, string time, string reason, Guid? approvedBy, CancellationToken ct)
    {
        try { await events.ChangedAsync(v, cancelled, day, time, reason, approvedBy, ct); }
        catch (Exception) { /* the change stands even if the message could not be sent */ }
    }
}

/// <summary>The messages about a moved or cancelled visit, in each reader's language.</summary>
public sealed class NotificationPlanChangeEvents(IPlanStore store, NotificationService notify) : IPlanChangeEvents
{
    public async Task ChangedAsync(PlannedVisit before, bool cancelled, DateOnly day, string time, string reason, Guid? approvedBy, CancellationToken ct = default)
    {
        var args = new Dictionary<string, string>
        {
            ["owner"] = before.OwnerName, ["name"] = before.Name, ["day"] = day.ToString("yyyy-MM-dd"), ["time"] = time, ["reason"] = reason
        };
        var readers = before.Participants.Select(p => p.UserId);
        if (approvedBy is { } a) readers = readers.Append(a);
        foreach (var userId in readers.Where(id => id != before.OwnerId).Distinct())
        {
            if (await store.PersonAsync(userId, ct) is not { } person) continue;
            await notify.NotifyAsync(new NotifyRequest(userId, cancelled ? "plan.visit_cancelled" : "plan.visit_moved", args, person.Locale, "plan_item", before.ItemId), ct);
        }
    }
}
