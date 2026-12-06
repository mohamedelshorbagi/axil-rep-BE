using AxilRep.Application.Pricing;

namespace AxilRep.Application.Orders;

/// <summary>One product with the quantity to price.</summary>
public sealed record PriceInput(Guid ProductId, string Code, string NameEn, string NameAr, decimal UnitPrice, decimal ProductDiscountPct, int Qty);

/// <summary>
/// The only place an order total is calculated. Clients never send prices or totals.
/// Rounding: every money amount is rounded to 2 decimals, half away from zero (0.005 becomes 0.01), at these points only:
/// the net unit price of each line, and the cash discount of the whole order. Line totals are exact multiples of the net unit price,
/// so the lines always add up to the order total. Points are whole numbers worth PointValueEgp each, so they need no rounding.
/// Order: product discount (per line), then cash discount % of the remaining total (cash orders only), then special discount
/// (zero at placement; the sales manager sets it later), then points.
/// </summary>
public static class PriceEngine
{
    public static decimal Round(decimal v) => Math.Round(v, 2, MidpointRounding.AwayFromZero);

    /// <summary>The most points an order of this size can use: they can only bring the total down to zero, never below.</summary>
    public static int MaxPoints(decimal totalAfterCash, PricingSnapshot rules) =>
        rules.PointValueEgp <= 0 ? 0 : (int)Math.Floor(totalAfterCash / rules.PointValueEgp);

    /// <summary>Prices the lines. Returns an error text when the points do not fit the order.</summary>
    public static (PriceBreakdown? Price, string? Error) Price(IReadOnlyList<PriceInput> lines, string paymentMethod, PricingSnapshot rules, int pointsToUse)
    {
        var priced = lines.Select(l =>
        {
            var net = Round(l.UnitPrice * (100 - l.ProductDiscountPct) / 100m);
            return new PricedLine(l.ProductId, l.Code, l.NameEn, l.NameAr, l.Qty, l.UnitPrice, l.ProductDiscountPct, net, l.UnitPrice * l.Qty, net * l.Qty);
        }).ToList();

        var gross = priced.Sum(l => l.LineGross);
        var subtotal = priced.Sum(l => l.LineNet);
        var cashPct = paymentMethod == PaymentMethod.Cash ? rules.CashDiscountPct : 0m;
        var cash = Round(subtotal * cashPct / 100m);
        var afterCash = subtotal - cash;

        if (pointsToUse < 0) return (null, "Points cannot be negative");
        if (pointsToUse > MaxPoints(afterCash, rules)) return (null, "The points are worth more than the order total");
        var pointsValue = pointsToUse * rules.PointValueEgp;

        var net = afterCash - pointsValue;
        return (new PriceBreakdown(priced, gross, gross - subtotal, subtotal, cashPct, cash, pointsToUse, pointsValue, net, net > rules.SpecialDiscountThresholdEgp), null);
    }
}
