using System.Security.Claims;
using System.Text;
using AxilRep.Api.Admin;
using AxilRep.Api.Auth;
using AxilRep.Application.Admin;
using AxilRep.Api.Print;
using AxilRep.Application.Print;
using AxilRep.Application.Reports;

namespace AxilRep.Api.Reports;

/// <summary>Management reports; add <c>format=csv</c> to download one. Module "reports", permission <c>reports.view</c>.</summary>
public static class ReportEndpoints
{
    public const string View = "reports.view";

    private static ReportCaller Caller(ClaimsPrincipal u) => new(
        Guid.TryParse(u.FindFirstValue("sub"), out var id) ? id : Guid.Empty, u.HasClaim("permission", View), u.FindAll(JwtTokenIssuer.ScopeClaim).Select(c => c.Value).ToList());

    private static async Task<IResult> Render(AdminResult<ReportTable> r, string? format, string file, PrintService print, HttpContext http, string? lang)
    {
        if (!r.Succeeded)
            return r.Error == AdminError.Forbidden ? Results.Json(new { error = r.Message }, statusCode: 403) : Results.BadRequest(new { error = r.Message });
        if (string.Equals(format, "csv", StringComparison.OrdinalIgnoreCase))
            return Results.File(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(ReportService.ToCsv(r.Value!))).ToArray(), "text/csv; charset=utf-8", file + ".csv");
        if (string.Equals(format, "html", StringComparison.OrdinalIgnoreCase)) return PrintResults.Html(http, await print.ReportAsync(r.Value!, lang));   // a printable page
        return Results.Ok(r.Value);
    }

    private static DateOnly Today(TimeProvider c) => DateOnly.FromDateTime(c.GetUtcNow().UtcDateTime);

    public static void MapReportEndpoints(this WebApplication app)
    {
        var g = app.MapGroup("/reports").WithTags("Reports").RequireModule("reports").RequireAuthorization($"perm:{View}");
        g.MapGet("/sales", async (DateOnly? from, DateOnly? to, string? groupBy, string? format, string? lang, ReportService s, PrintService print, HttpContext h, ClaimsPrincipal me, TimeProvider c, CancellationToken ct) =>
            await Render(await s.SalesAsync(from ?? Today(c).AddMonths(-1), to ?? Today(c), groupBy, Caller(me), ct), format, "sales", print, h, lang));
        g.MapGet("/visits", async (DateOnly? from, DateOnly? to, string? format, string? lang, ReportService s, PrintService print, HttpContext h, ClaimsPrincipal me, TimeProvider c, CancellationToken ct) =>
            await Render(await s.VisitsAsync(from ?? Today(c).AddMonths(-1), to ?? Today(c), Caller(me), ct), format, "visits", print, h, lang));
        g.MapGet("/flagged-checkins", async (DateOnly? from, DateOnly? to, string? format, string? lang, ReportService s, PrintService print, HttpContext h, ClaimsPrincipal me, TimeProvider c, CancellationToken ct) =>
            await Render(await s.FlaggedAsync(from ?? Today(c).AddMonths(-1), to ?? Today(c), Caller(me), ct), format, "flagged-checkins", print, h, lang));
        g.MapGet("/not-visited", async (string? type, int? days, string? format, string? lang, ReportService s, PrintService print, HttpContext h, ClaimsPrincipal me, CancellationToken ct) =>
            await Render(await s.NotVisitedAsync(type, days, Caller(me), ct), format, "not-visited", print, h, lang));
        g.MapGet("/stock", async (int? expiringInDays, string? format, string? lang, ReportService s, PrintService print, HttpContext h, ClaimsPrincipal me, CancellationToken ct) =>
            await Render(await s.StockAsync(expiringInDays, Caller(me), ct), format, "stock", print, h, lang));
    }
}
