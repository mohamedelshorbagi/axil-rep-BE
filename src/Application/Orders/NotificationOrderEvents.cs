using AxilRep.Application.Notifications;

namespace AxilRep.Application.Orders;

/// <summary>Tells the pharmacy by notification (push and in-app) that its order moved. A change the pharmacy made itself is not announced back to it.</summary>
public sealed class NotificationOrderEvents(IOrderStore store, NotificationService notify) : IOrderEvents
{
    public static string EventType(string from, string to) => to switch
    {
        OrderStatus.Requested when from == OrderStatus.Preorder => "order.released",
        OrderStatus.Requested => "order.status_changed",
        _ => $"order.{to}"
    };

    public async Task PublishAsync(OrderStatusChanged e, CancellationToken ct = default)
    {
        var recipient = await store.GetPharmacyRecipientAsync(e.PharmacyId, ct);
        if (recipient?.UserId is not { } userId || userId == e.ChangedBy) return;
        var type = EventType(e.From, e.To);
        var args = new Dictionary<string, string> { ["order"] = $"#{e.OrderNo}", ["status"] = e.To, ["reason"] = string.IsNullOrWhiteSpace(e.Reason) ? "-" : e.Reason! };
        await notify.NotifyAsync(new NotifyRequest(userId, type, args, recipient.Value.Locale, "order", e.OrderId, null, e.PharmacyId), ct);
    }
}
