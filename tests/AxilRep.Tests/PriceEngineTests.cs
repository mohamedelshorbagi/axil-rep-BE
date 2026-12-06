using AxilRep.Application.Orders;
using AxilRep.Application.Pricing;

namespace AxilRep.Tests;

/// <summary>Each discount combination from the prototype's price rule: product, then cash %, then special, then points.</summary>
public class PriceEngineTests
{
    private static readonly PricingSnapshot Rules = new(2m, 5000m, 0.10m, 10m, 12);
    private static PriceInput Line(decimal price, decimal discount, int qty, string code = "P") => new(Guid.NewGuid(), code, "En", "Ar", price, discount, qty);

    [Fact]
    public void No_discount_cash_order_only_gets_the_cash_percent()
    {
        var (p, e) = PriceEngine.Price([Line(100m, 0, 3)], PaymentMethod.Cash, Rules, 0);
        Assert.Null(e);
        Assert.Equal(300m, p!.Gross);
        Assert.Equal(0m, p.ProductDiscount);
        Assert.Equal(6m, p.CashDiscount);
        Assert.Equal(294m, p.Net);
    }

    [Fact]
    public void Credit_orders_get_no_cash_discount()
    {
        var (p, _) = PriceEngine.Price([Line(100m, 0, 3)], PaymentMethod.Credit, Rules, 0);
        Assert.Equal(0m, p!.CashDiscountPct);
        Assert.Equal(0m, p.CashDiscount);
        Assert.Equal(300m, p.Net);
    }

    [Fact]
    public void Product_discount_comes_first_and_the_cash_percent_applies_to_what_is_left()
    {
        // 10% off 200 = 180 per unit, two units = 360; cash 2% of 360 = 7.20
        var (p, _) = PriceEngine.Price([Line(200m, 10m, 2)], PaymentMethod.Cash, Rules, 0);
        Assert.Equal(400m, p!.Gross);
        Assert.Equal(40m, p.ProductDiscount);
        Assert.Equal(360m, p.Subtotal);
        Assert.Equal(7.20m, p.CashDiscount);
        Assert.Equal(352.80m, p.Net);
    }

    [Fact]
    public void Points_come_last_and_each_is_worth_ten_piastres()
    {
        // 360 - 7.20 cash = 352.80, minus 50 points (5.00) = 347.80
        var (p, e) = PriceEngine.Price([Line(200m, 10m, 2)], PaymentMethod.Cash, Rules, 50);
        Assert.Null(e);
        Assert.Equal(5.00m, p!.PointsValue);
        Assert.Equal(347.80m, p.Net);
    }

    [Fact]
    public void Points_cannot_bring_the_total_below_zero()
    {
        // total after cash is 98.00, so at most 980 points
        var one = new[] { Line(100m, 0, 1) };
        Assert.Equal(980, PriceEngine.MaxPoints(98m, Rules));
        Assert.Null(PriceEngine.Price(one, PaymentMethod.Cash, Rules, 981).Price);
        var (p, _) = PriceEngine.Price(one, PaymentMethod.Cash, Rules, 980);
        Assert.Equal(0m, p!.Net);
    }

    [Fact]
    public void Negative_points_are_refused() => Assert.NotNull(PriceEngine.Price([Line(10m, 0, 1)], PaymentMethod.Cash, Rules, -1).Error);

    [Theory]
    [InlineData("10.005", 0, "10.01")]   // half rounds away from zero
    [InlineData("10.004", 0, "10.00")]
    [InlineData("33.33", 10, "30.00")]   // 29.997 -> 30.00
    [InlineData("19.99", 15, "16.99")]   // 16.9915 -> 16.99
    public void The_net_unit_price_is_rounded_to_two_decimals_half_away_from_zero(string price, int pct, string expected)
    {
        var (p, _) = PriceEngine.Price([Line(decimal.Parse(price), pct, 1)], PaymentMethod.Credit, Rules, 0);
        Assert.Equal(decimal.Parse(expected), p!.Lines[0].UnitNetPrice);
    }

    [Fact]
    public void Lines_always_add_up_to_the_order_total_because_the_unit_price_is_rounded_before_multiplying()
    {
        var (p, _) = PriceEngine.Price([Line(19.99m, 15m, 7, "A"), Line(33.33m, 10m, 3, "B")], PaymentMethod.Credit, Rules, 0);
        Assert.Equal(p!.Lines.Sum(l => l.LineNet), p.Subtotal);
        Assert.Equal(p.Subtotal, p.Net);
        Assert.Equal(p.Gross - p.ProductDiscount, p.Subtotal);
    }

    [Fact]
    public void The_cash_discount_is_rounded_once_for_the_whole_order()
    {
        // 2% of 33.25 = 0.665 -> 0.67
        var (p, _) = PriceEngine.Price([Line(33.25m, 0, 1)], PaymentMethod.Cash, Rules, 0);
        Assert.Equal(0.67m, p!.CashDiscount);
        Assert.Equal(32.58m, p.Net);
    }

    [Theory]
    [InlineData(5000.01, true)]
    [InlineData(5000, false)]
    [InlineData(100, false)]
    public void A_special_discount_can_be_asked_for_only_above_the_threshold(double net, bool allowed)
    {
        var (p, _) = PriceEngine.Price([Line((decimal)net, 0, 1)], PaymentMethod.Credit, Rules, 0);
        Assert.Equal(allowed, p!.CanAskSpecialDiscount);
    }

    [Fact]
    public void A_changed_rule_applies_to_the_next_price()
    {
        var (p, _) = PriceEngine.Price([Line(100m, 0, 1)], PaymentMethod.Cash, Rules with { CashDiscountPct = 5m }, 0);
        Assert.Equal(5m, p!.CashDiscount);
    }
}
