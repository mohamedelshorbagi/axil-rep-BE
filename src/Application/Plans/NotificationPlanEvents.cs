using AxilRep.Application.Notifications;

namespace AxilRep.Application.Plans;

/// <summary>Tells the rep how the manager decided their weekly plan, in the rep's language.</summary>
public sealed class NotificationPlanEvents(IPlanStore store, NotificationService notify) : IPlanEvents
{
    public async Task DecidedAsync(PlanView plan, bool approved, bool withChanges, CancellationToken ct = default)
    {
        var recipient = await store.GetRepRecipientAsync(plan.RepId, ct);
        if (recipient?.UserId is not { } userId) return;
        var type = !approved ? "plan.rejected" : withChanges ? "plan.approved_changes" : "plan.approved";
        var args = new Dictionary<string, string> { ["week"] = plan.WeekStart.ToString("yyyy-MM-dd"), ["reason"] = plan.RejectReason ?? "" };
        await notify.NotifyAsync(new NotifyRequest(userId, type, args, recipient.Value.Locale, "weekly_plan", plan.Id), ct);
    }
}
