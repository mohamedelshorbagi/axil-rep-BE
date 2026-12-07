using AxilRep.Application.Admin;
using AxilRep.Application.Config;
using AxilRep.Application.Fulfilment;
using AxilRep.Application.Orders;
using AxilRep.Application.Reports;

namespace AxilRep.Application.Print;

/// <summary>Printable pages (HTML) for orders, the picking slip and reports. Access follows the screens they print: the same checks, then the page.</summary>
public sealed class PrintService(OrderService orders, OrderDeskService desk, FulfilmentService fulfilment, IOrderStore orderStore, CompanyConfigService config, TimeProvider clock)
{
    private async Task<(PrintBranding Branding, string Lang)> SetupAsync(string? lang, CancellationToken ct)
    {
        var c = await config.GetPublicAsync(ct);
        return (new PrintBranding(c.CompanyName, c.LogoUrl, c.PrimaryColor), PrintDocuments.Lang(lang, c.DefaultLocale));
    }

    /// <summary>The pharmacy's (or a rep's) printout of an order and its pre-order part.</summary>
    public async Task<AdminResult<string>> OrderAsync(Guid id, string? lang, OrderCaller who, CancellationToken ct = default)
    {
        var r = await orders.GetAsync(id, who, ct);
        if (!r.Succeeded) return AdminResult<string>.Fail(r.Error!.Value, r.Message!);
        var pharmacy = await orderStore.GetPharmacyAsync(r.Value![0].PharmacyId, ct);
        var (b, l) = await SetupAsync(lang, ct);
        return AdminResult<string>.Ok(PrintDocuments.OrderPrint(r.Value, pharmacy?.Name ?? "", b, l, clock.GetUtcNow()));
    }

    /// <summary>Tele sales' printout of an order in their areas.</summary>
    public async Task<AdminResult<string>> DeskOrderAsync(Guid id, string? lang, DeskCaller who, CancellationToken ct = default)
    {
        var r = await desk.GetAsync(id, who, ct);
        if (!r.Succeeded) return AdminResult<string>.Fail(r.Error!.Value, r.Message!);
        var (b, l) = await SetupAsync(lang, ct);
        return AdminResult<string>.Ok(PrintDocuments.OrderPrint([r.Value!.Order], r.Value.PharmacyName, b, l, clock.GetUtcNow()));
    }

    public async Task<AdminResult<string>> PickingSlipAsync(Guid id, string? lang, CancellationToken ct = default)
    {
        var r = await fulfilment.GetAsync(id, ct);
        if (!r.Succeeded) return AdminResult<string>.Fail(r.Error!.Value, r.Message!);
        string? rep = r.Value!.DeliveryRepId is { } repId ? (await fulfilment.DeliveryRepsAsync(ct)).FirstOrDefault(x => x.Id == repId)?.FullName : null;
        var (b, l) = await SetupAsync(lang, ct);
        return AdminResult<string>.Ok(PrintDocuments.PickingSlip(r.Value, rep, b, l, clock.GetUtcNow()));
    }

    public async Task<string> ReportAsync(ReportTable table, string? lang, CancellationToken ct = default)
    {
        var (b, l) = await SetupAsync(lang, ct);
        return PrintDocuments.Report(table, b, l, clock.GetUtcNow());
    }
}
