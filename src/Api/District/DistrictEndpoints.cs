using System.Security.Claims;
using AxilRep.Api.Admin;
using AxilRep.Api.Auth;
using AxilRep.Application.Admin;
using AxilRep.Application.District;

namespace AxilRep.Api.District;

/// <summary>
/// The web app's district manager screens: dashboard, sample planning, sample requests and report, and the pharmacies linked to the team.
/// A manager works with the reps below them in the manager tree; a caller with global scope (admin) works with every medical rep.
/// </summary>
public static class DistrictEndpoints
{
    public const string View = "district.view", SamplesManage = "samples.manage", PharmaciesView = "pharmacies.view", PharmaciesManage = "pharmacies.manage";

    private static DistrictCaller Caller(ClaimsPrincipal u) => new(
        Guid.TryParse(u.FindFirstValue("sub"), out var id) ? id : Guid.Empty, u.FindAll(JwtTokenIssuer.ScopeClaim).Any(c => c.Value == "global"));

    private static string? Ip(HttpContext h) => h.Connection.RemoteIpAddress?.ToString();

    private static IResult Result<T>(AdminResult<T> r) => r.Succeeded ? Results.Ok(r.Value) : r.Error switch
    {
        AdminError.NotFound => Results.NotFound(new { error = r.Message }),
        AdminError.Conflict => Results.Conflict(new { error = r.Message }),
        AdminError.Forbidden => Results.Json(new { error = r.Message }, statusCode: StatusCodes.Status403Forbidden),
        _ => Results.BadRequest(new { error = r.Message })
    };

    public static void MapDistrictEndpoints(this WebApplication app)
    {
        app.MapGroup("/district").WithTags("District").RequireAuthorization($"perm:{View}")
            .MapGet("/dashboard", async (string? month, DistrictService s, ClaimsPrincipal me, CancellationToken ct) => Result(await s.DashboardAsync(month, Caller(me), ct)));

        var samples = app.MapGroup("/samples").WithTags("Samples").RequireModule("visits").RequireAuthorization($"perm:{SamplesManage}");
        samples.MapGet("/allocations", async (string? month, TeamSampleService s, ClaimsPrincipal me, CancellationToken ct) => Result(await s.AllocationAsync(month, Caller(me), ct)));
        samples.MapPut("/allocations", async (SaveAllocationRequest r, TeamSampleService s, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            Result(await s.SaveAllocationAsync(r, Caller(me), Ip(h), ct)));
        samples.MapGet("/requests", async (string? status, int? skip, int? take, TeamSampleService s, ClaimsPrincipal me, CancellationToken ct) =>
            Result(await s.RequestsAsync(status, skip ?? 0, take ?? 20, Caller(me), ct)));
        samples.MapPost("/requests/{id:guid}/decision", async (Guid id, DecideSampleRequest d, TeamSampleService s, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            Result(await s.DecideAsync(id, d, Caller(me), Ip(h), ct)));
        samples.MapGet("/report", async (DateOnly? from, DateOnly? to, TeamSampleService s, ClaimsPrincipal me, CancellationToken ct) => Result(await s.ReportAsync(from, to, Caller(me), ct)));

        var pharmacies = app.MapGroup("/pharmacies").WithTags("Pharmacies").RequireModule("visits");
        pharmacies.MapGet("/areas", async (DistrictService s, ClaimsPrincipal me, CancellationToken ct) => Result(await s.AreasAsync(Caller(me), ct)))
            .RequireAuthorization($"perm:{PharmaciesView}");
        pharmacies.MapGet("/linked", async (string? search, int? skip, int? take, DistrictService s, ClaimsPrincipal me, CancellationToken ct) =>
            Result(await s.LinkedAsync(search, skip ?? 0, take ?? 20, Caller(me), ct))).RequireAuthorization($"perm:{PharmaciesView}");
        pharmacies.MapPost("/linked", async (NewPharmacy p, DistrictService s, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
        {
            var r = await s.AddPharmacyAsync(p, Caller(me), Ip(h), ct);
            return r.Succeeded ? Results.Created($"/pharmacies/linked/{r.Value!.Id}", r.Value) : Result(r);
        }).RequireAuthorization($"perm:{PharmaciesManage}");
    }
}
