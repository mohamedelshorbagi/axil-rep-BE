using System.Security.Claims;
using AxilRep.Api.Admin;
using AxilRep.Api.Auth;
using AxilRep.Api.Print;
using AxilRep.Application.Admin;
using AxilRep.Application.CoreRate;
using AxilRep.Application.Print;
using AxilRep.Application.Reports;

namespace AxilRep.Api.CoreRate;

/// <summary>Core Rate. Who sees whom follows the reporting tree, checked by the service; <c>format=xlsx</c> downloads, <c>format=html</c> prints.</summary>
public static class CoreRateEndpoints
{
    public const string XlsxType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    private static Guid Me(ClaimsPrincipal u) => Guid.TryParse(u.FindFirstValue("sub"), out var id) ? id : Guid.Empty;

    private static IResult Result<T>(AdminResult<T> r) => r.Succeeded ? Results.Ok(r.Value)
        : r.Error == AdminError.Forbidden ? Results.Json(new { error = r.Message }, statusCode: 403) : Results.BadRequest(new { error = r.Message });

    public static void MapCoreRateEndpoints(this WebApplication app)
    {
        var g = app.MapGroup("/core-rate").WithTags("Core Rate").RequireAuthorization().RequireModule("weekly_plans");

        g.MapGet("/employees", async (CoreRateService s, ClaimsPrincipal me, CancellationToken ct) => Result(await s.EmployeesAsync(Me(me), ct)));

        g.MapGet("", async (string? period, DateOnly? date, Guid? userId, string? format, string? lang, CoreRateService s, ITableExport excel, PrintService print, HttpContext http, ClaimsPrincipal me, CancellationToken ct) =>
        {
            var r = await s.ReportAsync(period, date, userId, Me(me), ct);
            var xlsx = string.Equals(format, "xlsx", StringComparison.OrdinalIgnoreCase);
            if (!r.Succeeded || !(xlsx || string.Equals(format, "html", StringComparison.OrdinalIgnoreCase))) return Result(r);
            var l = await s.LanguageAsync(lang, Me(me), ct);
            var table = CoreRateService.Table(r.Value!, l);
            return xlsx ? (IResult)Results.File(excel.Xlsx(table, l), XlsxType, "core-rate.xlsx") : PrintResults.Html(http, await print.ReportAsync(table, l, ct));
        });

        g.MapGet("/targets/{userId:guid}", async (Guid userId, DateOnly from, DateOnly to, CoreRateService s, ClaimsPrincipal me, CancellationToken ct) =>
            Result(await s.TargetsOfAsync(userId, from, to, Me(me), ct)));
        g.MapPut("/targets/{userId:guid}/default", async (Guid userId, DefaultTargetRequest body, CoreRateService s, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            Result(await s.SetDefaultAsync(userId, body, Me(me), h.Connection.RemoteIpAddress?.ToString(), ct)));
        g.MapPut("/targets/{userId:guid}/days/{day}", async (Guid userId, DateOnly day, DayTargetRequest body, CoreRateService s, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            Result(await s.SetDayAsync(userId, day, body.Visits, Me(me), h.Connection.RemoteIpAddress?.ToString(), ct)));
        g.MapDelete("/targets/{userId:guid}/days/{day}", async (Guid userId, DateOnly day, CoreRateService s, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            Result(await s.SetDayAsync(userId, day, null, Me(me), h.Connection.RemoteIpAddress?.ToString(), ct)));
    }
}
