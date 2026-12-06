using System.Security.Claims;
using AxilRep.Api.Admin;
using AxilRep.Api.Auth;
using AxilRep.Application.Admin;
using AxilRep.Application.Doctors;

namespace AxilRep.Api.Doctors;

public static class DoctorEndpoints
{
    private const string Module = "doctors";
    public const string View = "doctors.view", Manage = "doctors.manage";

    private static DoctorCaller Caller(ClaimsPrincipal u) => new(
        Guid.TryParse(u.FindFirstValue("sub"), out var id) ? id : Guid.Empty,
        u.HasClaim("permission", Manage),
        u.FindAll(JwtTokenIssuer.ScopeClaim).Select(c => c.Value).ToList());

    private static string? Ip(HttpContext h) => h.Connection.RemoteIpAddress?.ToString();

    private static IResult Fail(AdminError e, string message) => e switch
    {
        AdminError.NotFound => Results.NotFound(new { error = message }),
        AdminError.Conflict => Results.Conflict(new { error = message }),
        AdminError.Forbidden => Results.Json(new { error = message }, statusCode: StatusCodes.Status403Forbidden),
        _ => Results.BadRequest(new { error = message })
    };

    private static IResult Result<T>(AdminResult<T> r) => r.Succeeded ? Results.Ok(r.Value) : Fail(r.Error!.Value, r.Message!);

    public static void MapDoctorEndpoints(this WebApplication app)
    {
        var g = app.MapGroup("/doctors").WithTags("Doctors").RequireAuthorization().RequireModule(Module);

        // reading: doctors.view (a rep sees their own doctors) or doctors.manage (a manager sees the doctors of their areas)
        var read = g.MapGroup("").RequireAuthorization(p => p.RequireAssertion(c => c.User.HasClaim("permission", View) || c.User.HasClaim("permission", Manage)));
        read.MapGet("", async (string? search, Guid? areaId, Guid? specialtyId, Guid? classId, Guid? repId, bool? unassigned, bool? includeInactive, int? skip, int? take,
            DoctorService svc, ClaimsPrincipal me, CancellationToken ct) =>
            Result(await svc.ListAsync(new DoctorQuery(search, areaId, specialtyId, classId, repId, unassigned ?? false, includeInactive ?? false, skip ?? 0, take ?? 20), Caller(me), ct)));
        read.MapGet("/{id:guid}", async (Guid id, DoctorService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.GetAsync(id, Caller(me), ct)));
        read.MapGet("/{id:guid}/pharmacies", async (Guid id, DoctorService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.PharmaciesAsync(id, Caller(me), ct)));

        var write = g.MapGroup("").RequireAuthorization($"perm:{Manage}");
        // drop-downs for the manager's forms; registered before "/{id}" so the path is not read as an id
        write.MapGet("/lookups/reps", async (DoctorService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.RepsAsync(Caller(me), ct)));
        write.MapGet("/lookups/pharmacies", async (string? search, DoctorService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.PharmacyLookupAsync(search, Caller(me), ct)));
        write.MapPost("", async (DoctorInput r, DoctorService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
        {
            var res = await svc.CreateAsync(r, Caller(me), Ip(h), ct);
            return res.Succeeded ? Results.Created($"/doctors/{res.Value!.Id}", res.Value) : Fail(res.Error!.Value, res.Message!);
        });
        write.MapPut("/{id:guid}", async (Guid id, DoctorInput r, DoctorService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) => Result(await svc.UpdateAsync(id, r, Caller(me), Ip(h), ct)));
        write.MapPost("/{id:guid}/pharmacies", async (Guid id, LinkRequest r, DoctorService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) => Result(await svc.LinkAsync(id, r.PharmacyId, Caller(me), Ip(h), ct)));
        write.MapDelete("/{id:guid}/pharmacies/{pharmacyId:guid}", async (Guid id, Guid pharmacyId, DoctorService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) => Result(await svc.UnlinkAsync(id, pharmacyId, Caller(me), Ip(h), ct)));
        write.MapPut("/{id:guid}/rep", async (Guid id, AssignRequest r, DoctorService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) => Result(await svc.AssignAsync(id, r, Caller(me), Ip(h), ct)));
        write.MapGet("/{id:guid}/assignments", async (Guid id, DoctorService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.HistoryAsync(id, Caller(me), ct)));

        // a rep's territory
        var reps = app.MapGroup("/reps").WithTags("Doctors").RequireAuthorization($"perm:{Manage}").RequireModule(Module);
        reps.MapGet("/{repId:guid}/areas", async (Guid repId, DoctorService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.RepAreasAsync(repId, Caller(me), ct)));
        reps.MapPut("/{repId:guid}/areas", async (Guid repId, RepAreasRequest r, DoctorService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) => Result(await svc.SetRepAreasAsync(repId, r, Caller(me), Ip(h), ct)));
    }
}
