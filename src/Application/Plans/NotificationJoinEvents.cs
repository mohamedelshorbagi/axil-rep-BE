using AxilRep.Application.Notifications;

namespace AxilRep.Application.Plans;

/// <summary>Messages about a manager joining a visit, in each reader's language.</summary>
public sealed class NotificationJoinEvents(IPlanStore store, NotificationService notify) : IJoinEvents
{
    public async Task JoinedAsync(PlannedVisit visit, Guid joinerId, CancellationToken ct = default)
    {
        var joiner = await store.PersonAsync(joinerId, ct);
        var args = new Dictionary<string, string>
        {
            ["manager"] = joiner?.Name ?? "-", ["owner"] = visit.OwnerName, ["name"] = visit.Name, ["day"] = visit.Day.ToString("yyyy-MM-dd"), ["time"] = visit.Time
        };
        foreach (var userId in visit.Participants.Select(p => p.UserId).Prepend(visit.OwnerId).Where(id => id != joinerId).Distinct())
        {
            if (await store.PersonAsync(userId, ct) is not { } person) continue;
            var type = userId == visit.OwnerId ? "joint_visit.joined" : "joint_visit.joined_with_you";
            await notify.NotifyAsync(new NotifyRequest(userId, type, args, person.Locale, "plan_item", visit.ItemId), ct);
        }
    }
}
