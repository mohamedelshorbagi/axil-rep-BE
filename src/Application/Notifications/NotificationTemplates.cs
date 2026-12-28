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
            ["order.awaiting"] = new("Order waiting for a decision", "طلبك في انتظار القرار",
                "Order {order} is waiting for the special discount decision.", "الطلب {order} في انتظار قرار الخصم الخاص.",
                "Order {order} is waiting for the special discount decision.", "الطلب {order} في انتظار قرار الخصم الخاص."),
            ["order.accepted"] = new("Order accepted", "تم قبول الطلب",
                "Order {order} was accepted and will be prepared.", "تم قبول الطلب {order} وسيتم تجهيزه.",
                "Order {order} was accepted and will be prepared.", "تم قبول الطلب {order} وسيتم تجهيزه."),
            ["order.preparing"] = new("Order being prepared", "جارٍ تجهيز الطلب",
                "Order {order} is being prepared.", "جارٍ تجهيز الطلب {order}.",
                "Order {order} is being prepared.", "جارٍ تجهيز الطلب {order}."),
            ["order.ontheway"] = new("Order on the way", "طلبك في الطريق",
                "Order {order} is on its way to you.", "الطلب {order} في الطريق إليك.",
                "Order {order} is on its way to you.", "الطلب {order} في الطريق إليك."),
            ["order.delivered"] = new("Order delivered", "تم تسليم الطلب",
                "Order {order} was delivered.", "تم تسليم الطلب {order}.",
                "Order {order} was delivered.", "تم تسليم الطلب {order}."),
            ["order.cancelled"] = new("Order cancelled", "تم إلغاء الطلب",
                "Order {order} was cancelled.", "تم إلغاء الطلب {order}.",
                "Order {order} was cancelled.", "تم إلغاء الطلب {order}."),
            ["order.rejected"] = new("Order rejected", "تم رفض الطلب",
                "Order {order} was rejected: {reason}", "تم رفض الطلب {order}: {reason}",
                "Order {order} was rejected: {reason}", "تم رفض الطلب {order}: {reason}"),
            ["order.released"] = new("Pre-order released", "تم إتاحة طلبك المسبق",
                "Stock arrived: pre-order {order} is now being processed.", "وصل المخزون: يتم الآن تجهيز الطلب المسبق {order}.",
                "Stock arrived: pre-order {order} is now being processed.", "وصل المخزون: يتم الآن تجهيز الطلب المسبق {order}."),
            ["special_discount.decided"] = new("Special discount decision", "قرار الخصم الخاص",
                "Your special discount request for order {order} was {decision}.",
                "تم {decision} طلب الخصم الخاص للطلب {order}.",
                "Special discount for order {order}: {decision}.", "الخصم الخاص للطلب {order}: {decision}."),
            ["points.earned"] = new("Points earned", "تم إضافة نقاط",
                "You earned {points} points for order {order}.", "حصلت على {points} نقطة للطلب {order}.",
                "You earned {points} points for order {order}.", "حصلت على {points} نقطة للطلب {order}."),
            ["points.refunded"] = new("Points returned", "تم إرجاع النقاط",
                "{points} points were returned for order {order}.", "تم إرجاع {points} نقطة للطلب {order}.",
                "{points} points were returned for order {order}.", "تم إرجاع {points} نقطة للطلب {order}."),
            ["points.invoice_approved"] = new("Invoice approved", "تمت الموافقة على الفاتورة",
                "Invoice {invoice} was approved: {points} points added.", "تمت الموافقة على الفاتورة {invoice}: تمت إضافة {points} نقطة.",
                "Invoice {invoice} was approved: {points} points added.", "تمت الموافقة على الفاتورة {invoice}: تمت إضافة {points} نقطة."),
            ["points.invoice_rejected"] = new("Invoice rejected", "تم رفض الفاتورة",
                "Invoice {invoice} was rejected: {reason}", "تم رفض الفاتورة {invoice}: {reason}",
                "Invoice {invoice} was rejected: {reason}", "تم رفض الفاتورة {invoice}: {reason}"),
            ["offer.new"] = new("{title}", "{title}",
                "{body} (until {ends})", "{body} (حتى {ends})",
                "{title} - {body} (until {ends})", "{title} - {body} (حتى {ends})"),
            ["master_data.reviewed"] = new("Data suggestion reviewed", "تمت مراجعة اقتراح تعديل البيانات",
                "Your suggested change for {name} was {status}: {reason}", "اقتراحك لتعديل {name} أصبح {status}: {reason}",
                "Your suggested change for {name} was {status}.", "اقتراحك لتعديل {name} أصبح {status}."),
            ["request.answered"] = new("Request answered", "تم الرد على الطلب",
                "Your request about {doctor} is {status}: {response}", "طلبك بخصوص {doctor} أصبح {status}: {response}",
                "Your request about {doctor} is {status}.", "طلبك بخصوص {doctor} أصبح {status}."),
            ["reminder.due"] = new("Reminder", "تذكير",
                "{text}", "{text}", "{text}", "{text}"),
            ["joint_visit.requested"] = new("Joint visit request", "طلب زيارة مشتركة",
                "{rep} asked you to join a visit.", "طلب منك {rep} مشاركة زيارة.",
                "{rep} asked you to join a visit.", "طلب منك {rep} مشاركة زيارة."),
            ["joint_visit.answered"] = new("Joint visit update", "تحديث الزيارة المشتركة",
                "{manager} marked the joint visit {status}.", "قام {manager} بتحديث الزيارة المشتركة إلى {status}.",
                "{manager} marked the joint visit {status}.", "قام {manager} بتحديث الزيارة المشتركة إلى {status}."),
            ["joint_visit.proposed"] = new("Joint visit: new time", "زيارة مشتركة: موعد جديد",
                "{manager} proposed another time for the joint visit: {at}.", "اقترح {manager} موعدًا آخر للزيارة المشتركة: {at}.",
                "{manager} proposed {at} for the joint visit.", "اقترح {manager} موعد {at} للزيارة المشتركة."),
            ["joint_visit.joined"] = new("A manager joined your visit", "انضم مدير إلى زيارتك",
                "{manager} joined your visit to {name} on {day} at {time}.", "انضم {manager} إلى زيارتك لـ {name} يوم {day} الساعة {time}.",
                "{manager} joined your visit to {name} on {day} at {time}.", "انضم {manager} إلى زيارتك لـ {name} يوم {day} الساعة {time}."),
            ["joint_visit.joined_with_you"] = new("Another person joined the visit", "انضم شخص آخر إلى الزيارة",
                "{manager} joined the visit to {name} with {owner} on {day} at {time}.", "انضم {manager} إلى زيارة {name} مع {owner} يوم {day} الساعة {time}.",
                "{manager} joined the visit to {name} with {owner} on {day} at {time}.", "انضم {manager} إلى زيارة {name} مع {owner} يوم {day} الساعة {time}."),
            ["joint_visit.also_joined"] = new("Another person joined the visit", "انضم شخص آخر إلى الزيارة",
                "{manager} joined a visit you are on with {owner}.", "انضم {manager} إلى زيارة أنت مشارك فيها مع {owner}.",
                "{manager} joined a visit you are on with {owner}.", "انضم {manager} إلى زيارة أنت مشارك فيها مع {owner}."),
            ["sample_request.approved"] = new("Sample request approved", "تمت الموافقة على طلب العينات",
                "{units} units of {product} were added to your samples.", "تمت إضافة {units} وحدة من {product} إلى عيناتك.",
                "{units} units of {product} were added to your samples.", "تمت إضافة {units} وحدة من {product} إلى عيناتك."),
            ["sample_request.rejected"] = new("Sample request rejected", "تم رفض طلب العينات",
                "Your request for {units} units of {product} was rejected: {reason}", "تم رفض طلبك لعدد {units} وحدة من {product}: {reason}",
                "Sample request for {product} rejected: {reason}", "رُفض طلب عينات {product}: {reason}"),
            ["plan.approved"] = new("Plan approved", "تم اعتماد الخطة",
                "Your plan for the week of {week} was approved.", "تم اعتماد خطتك للأسبوع الذي يبدأ {week}.",
                "Your plan for the week of {week} was approved.", "تم اعتماد خطتك للأسبوع الذي يبدأ {week}."),
            ["plan.approved_changes"] = new("Plan approved with changes", "تم اعتماد الخطة مع تعديلات",
                "Your plan for the week of {week} was approved with changes. Open it to see them.", "تم اعتماد خطتك للأسبوع الذي يبدأ {week} مع تعديلات. افتحها لرؤيتها.",
                "Your plan for the week of {week} was approved with changes.", "تم اعتماد خطتك للأسبوع الذي يبدأ {week} مع تعديلات."),
            ["plan.rejected"] = new("Plan sent back", "تمت إعادة الخطة",
                "Your plan for the week of {week} was sent back: {reason}", "تمت إعادة خطتك للأسبوع الذي يبدأ {week}: {reason}",
                "Plan for {week} sent back: {reason}", "أُعيدت خطة {week}: {reason}")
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
