using System.Security.Claims;
using AxilRep.Api.Admin;
using AxilRep.Api.Auth;
using AxilRep.Application.Admin;
using AxilRep.Application.FieldWork;

namespace AxilRep.Api.FieldWork;

/// <summary>What a rep raises in the field (requests, reminders, joint visits, product ratings) and what a manager answers. Module "visits".</summary>
public static class FieldWorkEndpoints
{
    public const string Rep = "field.rep", Manage = "field.manage", JointManage = "joint_visits.manage";

    internal static FieldCaller Caller(ClaimsPrincipal u) => new(
        Guid.TryParse(u.FindFirstValue("sub"), out var id) ? id : Guid.Empty, u.HasClaim("permission", Rep), u.HasClaim("permission", Manage), u.HasClaim("permission", Manage) || u.HasClaim("permission", JointManage),
        u.FindAll(JwtTokenIssuer.ScopeClaim).Select(c => c.Value).ToList());

    private static string? Ip(HttpContext h) => h.Connection.RemoteIpAddress?.ToString();

    private static IResult Result<T>(AdminResult<T> r) => r.Succeeded ? Results.Ok(r.Value) : r.Error switch
    {
        AdminError.NotFound => Results.NotFound(new { error = r.Message }),
        AdminError.Conflict => Results.Conflict(new { error = r.Message }),
        AdminError.Forbidden => Results.Json(new { error = r.Message }, statusCode: StatusCodes.Status403Forbidden),
        _ => Results.BadRequest(new { error = r.Message })
    };

    private static IResult Created<T>(AdminResult<T> r, string url) => r.Succeeded ? Results.Created(url, r.Value) : Result(r);

    public static void MapFieldWorkEndpoints(this WebApplication app)
    {
        var any = app.MapGroup("").WithTags("Field work").RequireModule("visits")
            .RequireAuthorization(p => p.RequireAssertion(c => c.User.HasClaim("permission", Rep) || c.User.HasClaim("permission", Manage)));

        any.MapGet("/doctor-requests", async (string? status, Guid? repId, int? skip, int? take, FieldWorkService s, ClaimsPrincipal me, CancellationToken ct) =>
            Result(await s.ListRequestsAsync(new RequestQuery(status, repId, skip ?? 0, take ?? 20), Caller(me), ct)));
        any.MapGet("/doctor-requests/{id:guid}", async (Guid id, FieldWorkService s, ClaimsPrincipal me, CancellationToken ct) => Result(await s.GetRequestAsync(id, Caller(me), ct)));

        any.MapGet("/reminders", async (DateTimeOffset? from, DateTimeOffset? to, bool? includeDone, FieldWorkService s, ClaimsPrincipal me, CancellationToken ct) =>
            Result(await s.RemindersAsync(from, to, includeDone ?? false, Caller(me), ct)));
        any.MapPost("/reminders", async (ReminderInput r, FieldWorkService s, ClaimsPrincipal me, CancellationToken ct) => Created(await s.AddReminderAsync(r, Caller(me), ct), "/reminders"));
        any.MapPost("/reminders/{id:guid}/done", async (Guid id, FieldWorkService s, ClaimsPrincipal me, CancellationToken ct) => Result(await s.CompleteReminderAsync(id, Caller(me), ct)));
        any.MapDelete("/reminders/{id:guid}", async (Guid id, FieldWorkService s, ClaimsPrincipal me, CancellationToken ct) => Result(await s.DeleteReminderAsync(id, Caller(me), ct)));

        // Without skip/take: the list the field app reads (unchanged). With skip/take: the web app's manager page {items,total}.
        var joint = app.MapGroup("/joint-visits").WithTags("Field work").RequireModule("visits")
            .RequireAuthorization(p => p.RequireAssertion(c => c.User.HasClaim("permission", Rep) || c.User.HasClaim("permission", Manage) || c.User.HasClaim("permission", JointManage)));
        joint.MapGet("", async (string? status, bool? asManager, int? skip, int? take, FieldWorkService s, ClaimsPrincipal me, CancellationToken ct) =>
            skip is null && take is null ? Result(await s.ListJointAsync(status, asManager ?? false, Caller(me), ct)) : Result(await s.JointDeskAsync(status, skip ?? 0, take ?? 20, Caller(me), ct)));
        var jointDesk = app.MapGroup("/joint-visits").WithTags("Field work").RequireModule("visits")
            .RequireAuthorization(p => p.RequireAssertion(c => c.User.HasClaim("permission", Manage) || c.User.HasClaim("permission", JointManage)));
        jointDesk.MapPost("/{id:guid}/confirm", async (Guid id, FieldWorkService s, ClaimsPrincipal me, HttpContext h, CancellationToken ct) => Result(await s.ConfirmJointAsync(id, Caller(me), Ip(h), ct)));
        jointDesk.MapPost("/{id:guid}/propose", async (Guid id, ProposeJointRequest r, FieldWorkService s, ClaimsPrincipal me, HttpContext h, CancellationToken ct) => Result(await s.ProposeJointAsync(id, r, Caller(me), Ip(h), ct)));

        var rep = app.MapGroup("").WithTags("Field work").RequireModule("visits").RequireAuthorization($"perm:{Rep}");
        rep.MapPost("/doctor-requests", async (RaiseRequest r, FieldWorkService s, ClaimsPrincipal me, HttpContext h, CancellationToken ct) => Created(await s.RaiseAsync(r, Caller(me), Ip(h), ct), "/doctor-requests"));
        rep.MapPost("/joint-visits", async (JointVisitInput i, FieldWorkService s, ClaimsPrincipal me, HttpContext h, CancellationToken ct) => Created(await s.RequestJointAsync(i, Caller(me), Ip(h), ct), "/joint-visits"));
        rep.MapGet("/visits/{visitId:guid}/ratings", async (Guid visitId, FieldWorkService s, ClaimsPrincipal me, CancellationToken ct) => Result(await s.RatingStatusAsync(visitId, Caller(me), ct)));
        rep.MapPut("/visits/{visitId:guid}/ratings", async (Guid visitId, SetRatingsRequest r, FieldWorkService s, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            Result(await s.SetRatingsAsync(visitId, r, Caller(me), Ip(h), ct)));

        var mgr = app.MapGroup("").WithTags("Field work").RequireModule("visits").RequireAuthorization($"perm:{Manage}");
        mgr.MapPost("/doctor-requests/{id:guid}/resolve", async (Guid id, ResolveRequest r, FieldWorkService s, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            Result(await s.ResolveAsync(id, r, Caller(me), Ip(h), ct)));
        mgr.MapPost("/joint-visits/{id:guid}/decide", async (Guid id, DecideJointRequest d, FieldWorkService s, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            Result(await s.DecideJointAsync(id, d, Caller(me), Ip(h), ct)));
        mgr.MapPost("/joint-visits/{id:guid}/done", async (Guid id, FieldWorkService s, ClaimsPrincipal me, HttpContext h, CancellationToken ct) => Result(await s.FinishJointAsync(id, Caller(me), Ip(h), ct)));
        mgr.MapPost("/reminders/notify-due", async (FieldWorkService s, ClaimsPrincipal me, CancellationToken ct) => Result(await s.NotifyDueAsync(Caller(me), ct)));
    }
}
