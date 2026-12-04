namespace AxilRep.Application.Notifications;

/// <summary>One event's wording in both languages. {name} placeholders are filled from the arguments.</summary>
public sealed record NotificationTemplate(
    string TitleEn, string TitleAr, string BodyEn, string BodyAr, string SmsEn, string SmsAr);

public static class NotificationTemplates
{
    public static readonly IReadOnlyDictionary<string, NotificationTemplate> All =
        new Dictionary<string, NotificationTemplate>
        {
            ["password.setup"] = new("Set your password", "تعيين كلمة المرور",
                "Use the link we sent to set your password.", "استخدم الرابط المرسل لتعيين كلمة المرور.",
                "Set your password: {link}", "لتعيين كلمة المرور: {link}"),
            ["registration.approved"] = new("Registration approved", "تمت الموافقة على التسجيل",
                "Your pharmacy {pharmacy} is approved.", "تمت الموافقة على صيدليتك {pharmacy}.",
                "Your pharmacy {pharmacy} is approved.", "تمت الموافقة على صيدليتك {pharmacy}."),
            ["registration.rejected"] = new("Registration rejected", "تم رفض التسجيل",
                "Your registration was rejected: {reason}", "تم رفض التسجيل: {reason}",
                "Your registration was rejected: {reason}", "تم رفض التسجيل: {reason}"),
            ["order.status_changed"] = new("Order update", "تحديث الطلب",
                "Order {order} is now {status}.", "الطلب {order} أصبح {status}.",
                "Order {order} is now {status}.", "الطلب {order} أصبح {status}."),
            ["special_discount.decided"] = new("Special discount decision", "قرار الخصم الخاص",
                "Your special discount request for order {order} was {decision}.",
                "تم {decision} طلب الخصم الخاص للطلب {order}.",
                "Special discount for order {order}: {decision}.", "الخصم الخاص للطلب {order}: {decision}.")
        };

    public static string Render(string template, IReadOnlyDictionary<string, string> args)
    {
        var result = template;
        foreach (var (key, value) in args) result = result.Replace("{" + key + "}", value, StringComparison.Ordinal);
        var open = result.IndexOf('{');
        if (open >= 0 && result.IndexOf('}', open) > open)
            throw new ArgumentException($"A placeholder in '{template}' has no value.", nameof(args));
        return result;
    }
}
