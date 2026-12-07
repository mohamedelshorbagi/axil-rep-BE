using System.Security.Claims;
using AxilRep.Api.Admin;
using AxilRep.Api.Auth;
using AxilRep.Application.Admin;
using AxilRep.Application.Forecast;

namespace AxilRep.Api.Forecast;

/// <summary>The monthly forecast per product and the uploaded employee sales. Module "targets".</summary>
public static class ForecastEndpoints
{
    public const string ForecastView = "forecast.view", ForecastManage = "forecast.manage", SalesManage = "employee_sales.manage";

    private static SalesCaller Caller(ClaimsPrincipal u) => new(
        Guid.TryParse(u.FindFirstValue("sub"), out var id) ? id : Guid.Empty, u.HasClaim("permission", ForecastManage), u.HasClaim("permission", ForecastView), u.HasClaim("permission", SalesManage),
        u.FindAll(JwtTokenIssuer.ScopeClaim).Select(c => c.Value).ToList());

    private static IResult Result<T>(AdminResult<T> r) => r.Succeeded ? Results.Ok(r.Value) : r.Error switch
    {
        AdminError.NotFound => Results.NotFound(new { error = r.Message }),
        AdminError.Conflict => Results.Conflict(new { error = r.Message }),
        AdminError.Forbidden => Results.Json(new { error = r.Message }, statusCode: StatusCodes.Status403Forbidden),
        _ => Results.BadRequest(new { error = r.Message })
    };

    public static void MapForecastEndpoints(this WebApplication app)
    {
        var f = app.MapGroup("/forecast").WithTags("Forecast").RequireModule("targets")
            .RequireAuthorization(p => p.RequireAssertion(c => c.User.HasClaim("permission", ForecastView) || c.User.HasClaim("permission", ForecastManage)));
        f.MapGet("", async (DateOnly? from, DateOnly? to, Guid? productId, ForecastService s, ClaimsPrincipal me, TimeProvider clock, CancellationToken ct) =>
        {
            var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
            return Result(await s.ForecastAsync(from ?? new DateOnly(today.Year, today.Month, 1), to ?? today.AddMonths(11), productId, Caller(me), ct));
        });
        app.MapGroup("/forecast").WithTags("Forecast").RequireModule("targets").RequireAuthorization($"perm:{ForecastManage}")
            .MapPut("", async (SetForecastRequest r, ForecastService s, ClaimsPrincipal me, HttpContext h, CancellationToken ct) => Result(await s.SetForecastAsync(r, Caller(me), h.Connection.RemoteIpAddress?.ToString(), ct)));

        var e = app.MapGroup("/employee-sales").WithTags("Employee sales").RequireModule("targets").RequireAuthorization($"perm:{SalesManage}");
        e.MapGet("", async (DateOnly? from, DateOnly? to, Guid? employeeId, ForecastService s, ClaimsPrincipal me, CancellationToken ct) => Result(await s.SalesAsync(from, to, employeeId, Caller(me), ct)));
        e.MapGet("/imports", async (ForecastService s, ClaimsPrincipal me, CancellationToken ct) => Result(await s.ImportsAsync(Caller(me), ct)));
        e.MapPost("/preview", async (SalesUploadRequest r, ForecastService s, ClaimsPrincipal me, CancellationToken ct) => Result(await s.PreviewSalesAsync(r, Caller(me), ct)));
        e.MapPost("/upload", async (SalesUploadRequest r, ForecastService s, ClaimsPrincipal me, HttpContext h, CancellationToken ct) => Result(await s.UploadSalesAsync(r, Caller(me), h.Connection.RemoteIpAddress?.ToString(), ct)));
    }
}
