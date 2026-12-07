using AxilRep.Application.Fulfilment;
using AxilRep.Application.Orders;
using AxilRep.Application.Print;
using AxilRep.Application.Reports;

namespace AxilRep.Tests;

public class PrintDocumentsTests
{
    private static readonly PrintBranding Brand = new("Acme <Pharma>", "https://cdn.example/logo.png", "#123456");
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 9, 30, 0, TimeSpan.Zero);

    private static Order MakeOrder(string note = "ring <b>twice</b>") => new(Guid.NewGuid(), 1042, Guid.NewGuid(), OrderStatus.Accepted, PaymentMethod.Cash, note, null, false,
        200m, 20m, 5m, 9m, 0m, 0, 0m, 171m, Now,
        [new OrderLineView(Guid.NewGuid(), "P1", "Panadol", "بانادول", 2, 2, 100m, 10m, 90m), new OrderLineView(Guid.NewGuid(), "P2", "Zero", "صفر", 1, 0, 10m, 0m, 10m)]);

    [Fact]
    public void The_english_order_print_is_ltr_a4_and_lists_only_accepted_quantities()
    {
        var h = PrintDocuments.OrderPrint([MakeOrder()], "Al Amal", Brand, "en", Now);
        Assert.Contains("dir=\"ltr\"", h);
        Assert.Contains("size: A4", h);
        Assert.Contains("Panadol", h);
        Assert.DoesNotContain("Zero", h);          // accepted quantity 0
        Assert.Contains("171.00", h);
        Assert.Contains("#1042", h);
    }

    [Fact]
    public void The_arabic_print_is_rtl_with_arabic_labels_and_names()
    {
        var h = PrintDocuments.OrderPrint([MakeOrder()], "الأمل", Brand, "ar", Now);
        Assert.Contains("dir=\"rtl\"", h);
        Assert.Contains("بانادول", h);
        Assert.Contains("الصافي", h);
    }

    [Fact]
    public void Every_value_is_encoded_and_the_page_has_no_script()
    {
        var h = PrintDocuments.OrderPrint([MakeOrder()], "<script>alert(1)</script>", Brand, "en", Now);
        Assert.DoesNotContain("<script", h, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<b>twice", h);
        Assert.Contains("Acme &lt;Pharma&gt;", h);
    }

    [Fact]
    public void A_logo_that_is_not_https_is_left_out_and_a_bad_colour_falls_back()
    {
        var h = PrintDocuments.OrderPrint([MakeOrder()], "x", new PrintBranding("C", "javascript:alert(1)", "red;}</style>"), "en", Now);
        Assert.DoesNotContain("<img", h);
        Assert.DoesNotContain("javascript:", h);
        Assert.DoesNotContain("red;}", h);
    }

    [Fact]
    public void The_picking_slip_shows_batches_first_expiry_first_and_marks_a_shortage()
    {
        var o = MakeOrder();
        var plan = new PickPlan(o, "Al Amal",
        [
            new PickLine(Guid.NewGuid(), "P1", "Panadol", "بانادول", 5, 3, [new PickPart(Guid.NewGuid(), "B-7", new DateOnly(2027, 3, 1), 3)], false),
            new PickLine(Guid.NewGuid(), "P2", "Zero", "صفر", 1, 1, [new PickPart(Guid.NewGuid(), "B-9", new DateOnly(2027, 8, 1), 1)], true)
        ], false, null);
        var h = PrintDocuments.PickingSlip(plan, "Hassan", Brand, "en", Now);
        Assert.Contains("B-7", h);
        Assert.Contains("2027-03", h);
        Assert.Contains("SHORT", h);
        Assert.Contains("Hassan", h);
    }

    [Fact]
    public void A_report_prints_its_columns_and_rows_and_says_so_when_empty()
    {
        var t = new ReportTable("Sales", ["month", "orders", "amount_egp"], [["2026-11", 3, 150.5m], ["<x>", 1, 2m]]);
        var h = PrintDocuments.Report(t, Brand, "en", Now);
        Assert.Contains("Month", h);
        Assert.Contains("150.50", h);
        Assert.Contains("&lt;x&gt;", h);
        var empty = PrintDocuments.Report(new ReportTable("Sales", ["month"], []), Brand, "ar", Now);
        Assert.Contains("لا توجد بيانات", empty);
        Assert.Contains("dir=\"rtl\"", empty);
    }

    [Theory]
    [InlineData("ar", "x", "ar")]
    [InlineData("AR", "en", "ar")]
    [InlineData("en", "ar", "en")]
    [InlineData(null, "ar", "ar")]
    [InlineData("fr", "en", "en")]
    public void The_language_falls_back_to_the_company_default(string? asked, string fallback, string expected) => Assert.Equal(expected, PrintDocuments.Lang(asked, fallback));
}
