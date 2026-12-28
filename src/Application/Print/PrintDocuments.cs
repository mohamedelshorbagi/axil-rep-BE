using System.Globalization;
using System.Net;
using System.Text;
using AxilRep.Application.Fulfilment;
using AxilRep.Application.Orders;
using AxilRep.Application.Reports;

namespace AxilRep.Application.Print;

/// <summary>The company's name, logo and colour as they appear at the top of a printed page.</summary>
public sealed record PrintBranding(string CompanyName, string LogoUrl, string PrimaryColor);

/// <summary>
/// Printable pages as self-contained HTML: A4, Arabic right-to-left or English, no script, nothing loaded except the company logo. The browser prints them
/// or saves them as PDF, so Arabic letters are shaped by the browser's own fonts. Every value is HTML-encoded.
/// </summary>
public static class PrintDocuments
{
    public static string Lang(string? lang, string fallback = "en") => string.Equals(lang, "ar", StringComparison.OrdinalIgnoreCase) ? "ar" : string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase) ? "en" : fallback is "ar" ? "ar" : "en";

    private static readonly Dictionary<string, (string En, string Ar)> L = new()
    {
        ["order"] = ("Order", "طلب"), ["pickingSlip"] = ("Picking slip", "قائمة التجهيز"), ["pharmacy"] = ("Pharmacy", "الصيدلية"), ["date"] = ("Date", "التاريخ"),
        ["status"] = ("Status", "الحالة"), ["payment"] = ("Payment", "الدفع"), ["cash"] = ("Cash", "نقدًا"), ["credit"] = ("Credit", "آجل"),
        ["code"] = ("Code", "الكود"), ["product"] = ("Product", "المنتج"), ["qty"] = ("Qty", "الكمية"), ["unitPrice"] = ("Unit price", "سعر الوحدة"),
        ["discountPct"] = ("Discount %", "الخصم %"), ["netUnit"] = ("Net unit", "الصافي للوحدة"), ["lineTotal"] = ("Total", "الإجمالي"),
        ["gross"] = ("Gross total", "الإجمالي قبل الخصم"), ["productDiscount"] = ("Product discount", "خصم المنتجات"), ["cashDiscount"] = ("Cash discount", "خصم النقد"),
        ["specialDiscount"] = ("Special discount", "خصم خاص"), ["points"] = ("Points used", "نقاط مستخدمة"), ["net"] = ("Net total", "الصافي"),
        ["note"] = ("Note", "ملاحظة"), ["batches"] = ("Batches (first expiry first)", "التشغيلات (الأقرب صلاحية أولًا)"), ["expiry"] = ("exp", "صلاحية"),
        ["short"] = ("SHORT", "نقص"), ["picked"] = ("Picked", "تم"), ["deliveryRep"] = ("Delivery rep", "مندوب التوصيل"),
        ["pickedBy"] = ("Picked by", "جهّزه"), ["checkedBy"] = ("Checked by", "راجعه"), ["receivedBy"] = ("Received by (name, signature)", "استلمه (الاسم والتوقيع)"),
        ["generated"] = ("Printed", "طُبع في"), ["utc"] = ("UTC", "بالتوقيت العالمي"), ["egp"] = ("EGP", "جم"), ["noRows"] = ("No rows.", "لا توجد بيانات."),
        ["preorder"] = ("Pre-order", "طلب مسبق"), ["requested"] = ("Requested", "مطلوب"), ["awaiting"] = ("Awaiting discount", "بانتظار الخصم"), ["accepted"] = ("Accepted", "مقبول"),
        ["preparing"] = ("Preparing", "قيد التجهيز"), ["ontheway"] = ("On the way", "في الطريق"), ["delivered"] = ("Delivered", "تم التسليم"), ["cancelled"] = ("Cancelled", "ملغي"), ["rejected"] = ("Rejected", "مرفوض"),
        // report columns
        ["month"] = ("Month", "الشهر"), ["area"] = ("Area", "المنطقة"), ["name"] = ("Name", "الاسم"), ["orders"] = ("Orders", "الطلبات"), ["units"] = ("Units", "الوحدات"),
        ["amount_egp"] = ("Amount (EGP)", "المبلغ (جم)"), ["rep"] = ("Rep", "المندوب"), ["visits"] = ("Visits", "الزيارات"), ["completed"] = ("Completed", "المكتملة"),
        ["outside_zone"] = ("Outside zone", "خارج النطاق"), ["mock_location"] = ("Mock location", "موقع وهمي"), ["source"] = ("Source", "المصدر"), ["at"] = ("At", "الوقت"),
        ["within_zone"] = ("Within zone", "داخل النطاق"), ["distance_m"] = ("Distance (m)", "المسافة (م)"), ["reason"] = ("Reason", "السبب"), ["last_visit"] = ("Last visit", "آخر زيارة"),
        ["core_rate"] = ("Core Rate", "المعدل الأساسي"), ["role"] = ("Role", "الدور"), ["target"] = ("Target", "المستهدف"),
        ["working_days"] = ("Working days", "أيام العمل"), ["avg_per_day"] = ("Average per working day", "المتوسط لكل يوم عمل"), ["achievement_pct"] = ("Achievement %", "نسبة التحقيق %"),
        ["medical_rep"] = ("Medical Rep", "مندوب طبي"), ["district_manager"] = ("District Manager", "مدير المقاطعة"), ["area_manager"] = ("Area Manager", "مدير المنطقة"),
        ["frequency"] = ("Doctor Frequency", "تكرار زيارة الأطباء"), ["doctor"] = ("Doctor", "الطبيب"), ["single"] = ("Single", "فردية"),
        ["double"] = ("Double", "ثنائية"), ["triple"] = ("Triple", "ثلاثية"), ["by_employee"] = ("By employee", "حسب الموظف"),
        ["days_since"] = ("Days since", "أيام منذ"), ["product_code"] = ("Product code", "كود المنتج"), ["batch"] = ("Batch", "التشغيلة"), ["yes"] = ("yes", "نعم"), ["no"] = ("no", "لا")
    };

    /// <summary>A column or value name in the reader's language; the key itself when unknown.</summary>
    public static string Label(string key, string lang) => T(key, lang);

    private static string T(string key, string lang) => L.TryGetValue(key, out var v) ? (lang == "ar" ? v.Ar : v.En) : key;
    private static string E(string? s) => WebUtility.HtmlEncode(s ?? "");
    private static string N(decimal v) => v.ToString("0.00", CultureInfo.InvariantCulture);
    private static string Stamp(DateTimeOffset at, string lang) => $"{at.UtcDateTime:yyyy-MM-dd HH:mm} {T("utc", lang)}";

    private static string Color(string c) => System.Text.RegularExpressions.Regex.IsMatch(c ?? "", "^#[0-9a-fA-F]{3,8}$") ? c! : "#10b981";

    private static string Page(string lang, string title, PrintBranding b, string heading, string meta, string body, DateTimeOffset now)
    {
        var rtl = lang == "ar";
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html>\n<html lang=\"").Append(lang).Append("\" dir=\"").Append(rtl ? "rtl" : "ltr").Append("\">\n<head>\n<meta charset=\"utf-8\">\n");
        sb.Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n<title>").Append(E(title)).Append("</title>\n<style>\n");
        sb.Append("@page { size: A4; margin: 14mm; }\n");
        sb.Append("body { font-family: 'Noto Naskh Arabic','Segoe UI',Tahoma,Arial,sans-serif; color: #111; font-size: 12pt; margin: 0; }\n");
        sb.Append(".head { display: flex; align-items: center; justify-content: space-between; border-bottom: 3px solid ").Append(Color(b.PrimaryColor)).Append("; padding-bottom: 8px; margin-bottom: 12px; }\n");
        sb.Append(".head img { max-height: 48px; max-width: 160px; }\n.company { font-size: 16pt; font-weight: 700; }\nh1 { font-size: 15pt; margin: 0 0 4px; }\n");
        sb.Append(".meta { display: grid; grid-template-columns: repeat(2, 1fr); gap: 4px 24px; margin: 8px 0 14px; }\n.meta span { color: #555; }\n");
        sb.Append("table { width: 100%; border-collapse: collapse; margin-bottom: 12px; }\nth, td { border: 1px solid #999; padding: 4px 6px; text-align: start; vertical-align: top; }\n");
        sb.Append("th { background: #eee; }\ntd.num, th.num { text-align: end; font-variant-numeric: tabular-nums; }\n.totals { width: 60%; margin-inline-start: auto; }\n.totals td.k { color: #555; }\n");
        sb.Append(".short { color: #b00020; font-weight: 700; }\n.sign { display: flex; gap: 24px; margin-top: 36px; }\n.sign div { flex: 1; border-top: 1px solid #333; padding-top: 4px; font-size: 10pt; color: #444; }\n");
        sb.Append(".foot { margin-top: 18px; font-size: 9pt; color: #666; }\n.break { page-break-after: always; }\ntr { page-break-inside: avoid; }\n</style>\n</head>\n<body>\n");
        sb.Append("<div class=\"head\"><div class=\"company\">").Append(E(b.CompanyName)).Append("</div>");
        if (b.LogoUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || b.LogoUrl.StartsWith('/')) sb.Append("<img src=\"").Append(E(b.LogoUrl)).Append("\" alt=\"\">");
        sb.Append("</div>\n<h1>").Append(E(heading)).Append("</h1>\n").Append(meta).Append(body);
        sb.Append("<div class=\"foot\">").Append(E(T("generated", lang))).Append(": ").Append(E(Stamp(now, lang))).Append("</div>\n</body>\n</html>\n");
        return sb.ToString();
    }

    private static string Meta(string lang, params (string Key, string? Value)[] items) =>
        "<div class=\"meta\">" + string.Concat(items.Where(i => !string.IsNullOrEmpty(i.Value)).Select(i => $"<div><span>{E(T(i.Key, lang))}:</span> {E(i.Value)}</div>")) + "</div>\n";

    private static string StatusText(string status, string lang) => T(status, lang) is var t && t != status ? t : status;

    private static string OrderBlock(Order o, string pharmacyName, string lang, bool last)
    {
        var sb = new StringBuilder();
        sb.Append(Meta(lang, ("pharmacy", pharmacyName), ("date", Stamp(o.CreatedAt, lang)), ("status", StatusText(o.Status, lang)),
            ("payment", T(o.PaymentMethod, lang)), ("note", o.Note)));
        sb.Append("<table><thead><tr>");
        foreach (var (key, num) in new[] { ("code", false), ("product", false), ("qty", true), ("unitPrice", true), ("discountPct", true), ("netUnit", true), ("lineTotal", true) })
            sb.Append(num ? "<th class=\"num\">" : "<th>").Append(E(T(key, lang))).Append("</th>");
        sb.Append("</tr></thead><tbody>\n");
        foreach (var l in o.Lines)
        {
            var qty = l.QtyAccepted ?? l.QtyRequested;
            if (qty <= 0) continue;
            sb.Append("<tr><td>").Append(E(l.Code)).Append("</td><td>").Append(E(lang == "ar" && !string.IsNullOrWhiteSpace(l.NameAr) ? l.NameAr : l.NameEn)).Append("</td>")
              .Append("<td class=\"num\">").Append(qty).Append("</td><td class=\"num\">").Append(N(l.UnitPrice)).Append("</td><td class=\"num\">").Append(N(l.ProductDiscountPct))
              .Append("</td><td class=\"num\">").Append(N(l.UnitNetPrice)).Append("</td><td class=\"num\">").Append(N(l.UnitNetPrice * qty)).Append("</td></tr>\n");
        }
        sb.Append("</tbody></table>\n<table class=\"totals\"><tbody>\n");
        void Row(string key, decimal v, bool minus = false) => sb.Append("<tr><td class=\"k\">").Append(E(T(key, lang))).Append("</td><td class=\"num\">").Append(minus && v != 0 ? "-" : "").Append(N(v)).Append(' ').Append(E(T("egp", lang))).Append("</td></tr>\n");
        Row("gross", o.Gross); Row("productDiscount", o.ProductDiscount, true); Row("cashDiscount", o.CashDiscount, true);
        if (o.SpecialDiscount > 0) Row("specialDiscount", o.SpecialDiscount, true);
        if (o.PointsUsed > 0) Row("points", o.PointsValue, true);
        sb.Append("<tr><td class=\"k\"><b>").Append(E(T("net", lang))).Append("</b></td><td class=\"num\"><b>").Append(N(o.Net)).Append(' ').Append(E(T("egp", lang))).Append("</b></td></tr>\n</tbody></table>\n");
        sb.Append("<div class=\"sign\"><div>").Append(E(T("receivedBy", lang))).Append("</div></div>\n");
        if (!last) sb.Append("<div class=\"break\"></div>\n");
        return sb.ToString();
    }

    /// <summary>An invoice-style print of one or more orders (a main order and its pre-order part print on their own pages).</summary>
    public static string OrderPrint(IReadOnlyList<Order> orders, string pharmacyName, PrintBranding b, string lang, DateTimeOffset now)
    {
        var first = orders[0];
        var body = string.Concat(orders.Select((o, i) => (orders.Count > 1 ? $"<h1>{E(T("order", lang))} #{o.OrderNo}</h1>\n" : "") + OrderBlock(o, pharmacyName, lang, i == orders.Count - 1)));
        return Page(lang, $"{T("order", lang)} #{first.OrderNo}", b, $"{T("order", lang)} #{first.OrderNo}", "", body, now);
    }

    /// <summary>The warehouse's picking slip: what to pick, from which batches (first expiry first), with a tick box and the shortages marked.</summary>
    public static string PickingSlip(PickPlan plan, string? deliveryRepName, PrintBranding b, string lang, DateTimeOffset now)
    {
        var o = plan.Order;
        var sb = new StringBuilder();
        sb.Append(Meta(lang, ("pharmacy", plan.PharmacyName), ("date", Stamp(o.CreatedAt, lang)), ("status", StatusText(o.Status, lang)), ("deliveryRep", deliveryRepName), ("note", o.Note)));
        sb.Append("<table><thead><tr><th>").Append(E(T("code", lang))).Append("</th><th>").Append(E(T("product", lang))).Append("</th><th class=\"num\">").Append(E(T("qty", lang)))
          .Append("</th><th>").Append(E(T("batches", lang))).Append("</th><th>").Append(E(T("picked", lang))).Append("</th></tr></thead><tbody>\n");
        foreach (var l in plan.Lines)
        {
            var batches = string.Join("<br>", l.Parts.Select(p => $"{E(p.BatchNo)} &times; {p.Units} ({E(T("expiry", lang))} {p.ExpiryDate:yyyy-MM})"));
            if (!l.Covered) batches += (batches.Length > 0 ? "<br>" : "") + $"<span class=\"short\">{E(T("short", lang))}</span>";
            sb.Append("<tr><td>").Append(E(l.Code)).Append("</td><td>").Append(E(lang == "ar" && !string.IsNullOrWhiteSpace(l.NameAr) ? l.NameAr : l.NameEn)).Append("</td><td class=\"num\">")
              .Append(l.Qty).Append("</td><td>").Append(batches).Append("</td><td>&#9744;</td></tr>\n");
        }
        sb.Append("</tbody></table>\n<div class=\"sign\"><div>").Append(E(T("pickedBy", lang))).Append("</div><div>").Append(E(T("checkedBy", lang))).Append("</div></div>\n");
        return Page(lang, $"{T("pickingSlip", lang)} #{o.OrderNo}", b, $"{T("pickingSlip", lang)} - {T("order", lang)} #{o.OrderNo}", "", sb.ToString(), now);
    }

    /// <summary>A report table for printing: the same columns and rows as the screen and the CSV.</summary>
    public static string Report(ReportTable t, PrintBranding b, string lang, DateTimeOffset now)
    {
        var sb = new StringBuilder("<table><thead><tr>");
        var numeric = new bool[t.Columns.Count];
        foreach (var r in t.Rows) for (var i = 0; i < numeric.Length && i < r.Count; i++) if (r[i] is int or long or decimal or double) numeric[i] = true;
        for (var i = 0; i < t.Columns.Count; i++) sb.Append(numeric[i] ? "<th class=\"num\">" : "<th>").Append(E(T(t.Columns[i], lang))).Append("</th>");
        sb.Append("</tr></thead><tbody>\n");
        foreach (var r in t.Rows)
        {
            sb.Append("<tr>");
            for (var i = 0; i < t.Columns.Count; i++)
            {
                var v = i < r.Count ? r[i] : null;
                var s = v switch { null => "", bool x => T(x ? "yes" : "no", lang), decimal d => N(d), IFormattable f => f.ToString(null, CultureInfo.InvariantCulture), _ => v.ToString() ?? "" };
                sb.Append(numeric[i] ? "<td class=\"num\">" : "<td>").Append(E(s)).Append("</td>");
            }
            sb.Append("</tr>\n");
        }
        if (t.Rows.Count == 0) sb.Append("<tr><td colspan=\"").Append(Math.Max(1, t.Columns.Count)).Append("\">").Append(E(T("noRows", lang))).Append("</td></tr>\n");
        sb.Append("</tbody></table>\n");
        return Page(lang, t.Title, b, t.Title, "", sb.ToString(), now);
    }
}
