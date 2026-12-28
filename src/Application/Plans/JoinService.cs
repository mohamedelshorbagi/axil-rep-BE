using System.Text.Json;
using AxilRep.Application.Admin;

namespace AxilRep.Application.Plans;

/// <summary>
/// District and area managers join the planned visits of people below them: one record, several people, never a copy. A visit holds at most three people,
/// nobody twice, and a manager cannot be in two visits at the same time. The database repeats these rules.
/// A manager's own planned visit is marked done without a position.
/// </summary>
public sealed class JoinService(IJoinStore joins, IPlanStore plans, IJoinEvents events, TimeProvider? clock = null)
{
    public const int MaxParticipants = 2;   // besides the owner
    private static AdminResult<T> Fail<T>(AdminError e, string m) => AdminResult<T>.Fail(e, m);
    private static string Json(object o) => JsonSerializer.Serialize(o, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    public async Task<AdminResult<IReadOnlyList<PlannedVisit>>> TeamAsync(DateOnly weekStart, PlanCaller who, CancellationToken ct = default)
    {
        if (!who.CanEdit && !who.CanReview) return Fail<IReadOnlyList<PlannedVisit>>(AdminError.Forbidden, "You cannot see plans");
        return AdminResult<IReadOnlyList<PlannedVisit>>.Ok(await joins.TeamAsync(who.UserId, weekStart, ct));
    }

    /// <summary>The visit when the caller is a field manager above its owner; anybody else is told it does not exist.</summary>
    private async Task<(PlannedVisit? Visit, AdminResult<PlannedVisit>? Failure)> BelowMeAsync(Guid itemId, PlanCaller who, CancellationToken ct)
    {
        var me = await plans.PersonAsync(who.UserId, ct);
        if (!who.CanEdit || me is not { IsFieldManager: true }) return (null, Fail<PlannedVisit>(AdminError.Forbidden, "Only a district or area manager joins visits"));
        var v = await joins.ItemAsync(itemId, ct);
        if (v is null || !await plans.IsBelowAsync(v.OwnerId, who.UserId, ct)) return (null, Fail<PlannedVisit>(AdminError.NotFound, "Planned visit not found"));
        if (v.Cancelled) return (null, Fail<PlannedVisit>(AdminError.Conflict, "The planned visit is cancelled"));
        if (v.VisitStatus == "completed") return (null, Fail<PlannedVisit>(AdminError.Conflict, "The visit is completed; who took part cannot change"));
        return (v, null);
    }

    public async Task<AdminResult<PlannedVisit>> JoinAsync(Guid itemId, PlanCaller who, string? ip, CancellationToken ct = default)
    {
        var (v, failure) = await BelowMeAsync(itemId, who, ct);
        if (failure is not null) return failure;
        if (v!.PlanStatus is not ("submitted" or "approved")) return Fail<PlannedVisit>(AdminError.Conflict, "Only a sent or approved plan can be joined");
        if (v.Participants.Any(p => p.UserId == who.UserId)) return Fail<PlannedVisit>(AdminError.Conflict, "You are already on this visit");
        if (v.Participants.Count >= MaxParticipants) return Fail<PlannedVisit>(AdminError.Conflict, "A visit has at most three people");
        if (await plans.BusyAsync(who.UserId, v.Day, v.Time, v.ItemId, ct)) return Fail<PlannedVisit>(AdminError.Conflict, "You already have a visit at that time");
        var write = await joins.JoinAsync(itemId, who.UserId, v.OwnerId,
            new AuditRecord(who.UserId, "visit.join", "plan_item", itemId.ToString(), AfterJson: Json(new { owner = v.OwnerId, people = v.VisitType + 1 }), Ip: ip), ct);
        if (!write.Ok) return Fail<PlannedVisit>(AdminError.Conflict, write.Refused ?? "The visit can no longer be joined");
        try { await events.JoinedAsync(v, who.UserId, ct); }
        catch (Exception) { /* joining stands even if the message could not be sent */ }
        return AdminResult<PlannedVisit>.Ok((await joins.ItemAsync(itemId, ct))!);
    }

    public async Task<AdminResult<PlannedVisit>> LeaveAsync(Guid itemId, PlanCaller who, string? ip, CancellationToken ct = default)
    {
        var (v, failure) = await BelowMeAsync(itemId, who, ct);
        if (failure is not null) return failure;
        if (v!.Participants.All(p => p.UserId != who.UserId)) return Fail<PlannedVisit>(AdminError.Conflict, "You are not on this visit");
        var write = await joins.LeaveAsync(itemId, who.UserId, new AuditRecord(who.UserId, "visit.leave", "plan_item", itemId.ToString(), Ip: ip), ct);
        if (!write.Ok) return Fail<PlannedVisit>(AdminError.Conflict, write.Refused ?? "You can no longer leave this visit");
        return AdminResult<PlannedVisit>.Ok((await joins.ItemAsync(itemId, ct))!);
    }

    /// <summary>A manager marks their own planned doctor visit as made. Repeating it returns the visit as it is.</summary>
    public async Task<AdminResult<PlannedVisit>> CompleteOwnAsync(Guid itemId, PlanCaller who, string? ip, CancellationToken ct = default)
    {
        var me = await plans.PersonAsync(who.UserId, ct);
        if (!who.CanEdit || me is not { IsFieldManager: true }) return Fail<PlannedVisit>(AdminError.Forbidden, "Only a district or area manager marks a visit done this way");
        var v = await joins.ItemAsync(itemId, ct);
        if (v is null || v.OwnerId != who.UserId) return Fail<PlannedVisit>(AdminError.NotFound, "Planned visit not found");
        if (v.VisitStatus == "completed") return AdminResult<PlannedVisit>.Ok(v);
        if (v.Cancelled) return Fail<PlannedVisit>(AdminError.Conflict, "The planned visit is cancelled");
        if (v.DoctorId is not { } doctor) return Fail<PlannedVisit>(AdminError.Invalid, "Only a doctor visit can be marked done");
        // one day of slack: the company's day can be ahead of UTC
        if (v.Day > DateOnly.FromDateTime((clock ?? TimeProvider.System).GetUtcNow().UtcDateTime).AddDays(1)) return Fail<PlannedVisit>(AdminError.Invalid, "A visit cannot be marked done before its day");
        var write = await joins.CompleteOwnAsync(itemId, who.UserId, doctor, new AuditRecord(who.UserId, "visit.complete_manual", "plan_item", itemId.ToString(), Ip: ip), ct);
        if (!write.Ok) return Fail<PlannedVisit>(AdminError.Conflict, write.Refused ?? "The visit could not be recorded");
        return AdminResult<PlannedVisit>.Ok((await joins.ItemAsync(itemId, ct))!);
    }
}
