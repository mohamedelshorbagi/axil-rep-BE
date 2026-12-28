using System.Security.Claims;
using AxilRep.Api.Admin;
using AxilRep.Api.Auth;
using AxilRep.Api.CoreRate;
using AxilRep.Api.Print;
using AxilRep.Application.Admin;
using AxilRep.Application.CoreRate;
using AxilRep.Application.Frequency;
using AxilRep.Application.Print;
using AxilRep.Application.Reports;

namespace AxilRep.Api.Frequency;

/// <summary>Visits per doctor per month, within the caller's part of the reporting tree; <c>format=xlsx</c> downloads, <c>format=html</c> prints.</summary>
public static class FrequencyEndpoints
{
    public static void MapFrequencyEndpoints(this WebApplication app)
    {
        app.MapGroup("/frequency").WithTags("Doctor Frequency").RequireAuthorization().RequireModule("weekly_plans")
            .MapGet("", async (string? month, Guid? userId, string? format, string? lang, FrequencyService s, CoreRateService rate, ITableExport excel, PrintService print, HttpContext http, ClaimsPrincipal me, CancellationToken ct) =>
            {
                var viewer = Guid.TryParse(me.FindFirstValue("sub"), out var id) ? id : Guid.Empty;
                var r = await s.ReportAsync(month, userId, viewer, ct);
                if (!r.Succeeded)
                    return r.Error == AdminError.Forbidden ? Results.Json(new { error = r.Message }, statusCode: 403) : Results.BadRequest(new { error = r.Message });
                var xlsx = string.Equals(format, "xlsx", StringComparison.OrdinalIgnoreCase);
                if (!xlsx && !string.Equals(format, "html", StringComparison.OrdinalIgnoreCase)) return Results.Ok(r.Value);
                var l = await rate.LanguageAsync(lang, viewer, ct);
                var table = FrequencyService.Table(r.Value!, l);
                return xlsx ? (IResult)Results.File(excel.Xlsx(table, l), CoreRateEndpoints.XlsxType, "doctor-frequency.xlsx") : PrintResults.Html(http, await print.ReportAsync(table, l, ct));
            });
    }
}
