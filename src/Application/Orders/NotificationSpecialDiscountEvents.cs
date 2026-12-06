using AxilRep.Application.Notifications;

namespace AxilRep.Application.Orders;

/// <summary>Tells the pharmacy the outcome by notification and by SMS, in its own language.</summary>
public sealed class NotificationSpecialDiscountEvents(IOrderStore store, NotificationService notify) : ISpecialDiscountEvents
{
    public static string Decision(bool approved, bool arabic) => (approved, arabic) switch
    {
        (true, false) => "approved",
        (false, false) => "rejected",
        (true, true) => "قبول",
        _ => "رفض"
    };

    public async Task DecidedAsync(Order order, bool approved, CancellationToken ct = default)
    {
        var recipient = await store.GetPharmacyRecipientAsync(order.PharmacyId, ct);
        if (recipient?.UserId is not { } userId) return;
        var phone = await store.GetPharmacyPhoneAsync(order.PharmacyId, ct);
        var args = new Dictionary<string, string> { ["order"] = $"#{order.OrderNo}", ["decision"] = Decision(approved, recipient.Value.Locale == "ar") };
        await notify.NotifyAsync(new NotifyRequest(userId, "special_discount.decided", args, recipient.Value.Locale, "order", order.Id, phone, order.PharmacyId), ct);
    }
}
