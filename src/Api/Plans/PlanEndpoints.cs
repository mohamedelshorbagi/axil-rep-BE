using System.Security.Claims;
using AxilRep.Api.Admin;
using AxilRep.Api.Auth;
using AxilRep.Application.Admin;
using AxilRep.Application.Plans;

namespace AxilRep.Api.Plans;

public static class PlanEndpoints
{
    private const string Module = "weekly_plans";
    public const string Edit = "plans.edit", Review = "plans.review";

    private static PlanCaller Caller(ClaimsPrincipal u) => new(
        Guid.TryParse(u.FindFirstValue("sub"), out var id) ? id : Guid.Empty,
        u.HasClaim("permission", Edit), u.HasClaim("permission", Review),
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

    public static void MapPlanEndpoints(this WebApplication app)
    {
        var g = app.MapGroup("/plans").WithTags("Weekly plans").RequireAuthorization().RequireModule(Module);

        // the rep's own plan. "mine" is registered with the Edit permission; the {id:guid} routes below take a plan's id
        var mine = g.MapGroup("/mine").RequireAuthorization($"perm:{Edit}");
        mine.MapGet("/options", async (PlanService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.MyOptionsAsync(Caller(me), ct)));
        mine.MapGet("/overview", async (DateOnly? weekStart, PlanService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.OverviewAsync(weekStart, Caller(me), ct)));
        mine.MapPost("/{weekStart}/options", async (DateOnly weekStart, GenerateOptionsRequest? body, PlanOptionService svc, ClaimsPrincipal me, CancellationToken ct) =>
            Result(await svc.GenerateAsync(weekStart, body ?? new GenerateOptionsRequest(null, null, null, false, null, null), Caller(me), ct)));
        mine.MapPost("/{weekStart}/copy-from/{sourceWeekStart}", async (DateOnly weekStart, DateOnly sourceWeekStart, PlanService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            Result(await svc.CopyWeekAsync(weekStart, sourceWeekStart, Caller(me), Ip(h), ct)));
        mine.MapGet("/{weekStart}", async (DateOnly weekStart, PlanService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.MineAsync(weekStart, Caller(me), ct)));
        mine.MapPut("/{weekStart}", async (DateOnly weekStart, PlanContent body, PlanService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            Result(await svc.SaveMineAsync(weekStart, body, Caller(me), Ip(h), ct)));
        mine.MapPost("/{weekStart}/submit", async (DateOnly weekStart, PlanService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            Result(await svc.SubmitMineAsync(weekStart, Caller(me), Ip(h), ct)));

        // a manager marks their own planned visit done (no GPS)
        mine.MapPost("/items/{itemId:guid}/done", async (Guid itemId, JoinService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            Result(await svc.CompleteOwnAsync(itemId, Caller(me), Ip(h), ct)));
        // the owner moves or cancels one visit of a sent or approved plan, with a reason
        mine.MapPost("/items/{itemId:guid}/move", async (Guid itemId, MoveVisitRequest body, PlanChangeService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            Result(await svc.MoveAsync(itemId, body, Caller(me), Ip(h), ct)));
        mine.MapPost("/items/{itemId:guid}/cancel", async (Guid itemId, CancelVisitRequest body, PlanChangeService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            Result(await svc.CancelAsync(itemId, body, Caller(me), Ip(h), ct)));
        // district and area managers join or leave a planned visit of somebody below them
        mine.MapPost("/joined/{itemId:guid}", async (Guid itemId, JoinService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            Result(await svc.JoinAsync(itemId, Caller(me), Ip(h), ct)));
        mine.MapDelete("/joined/{itemId:guid}", async (Guid itemId, JoinService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            Result(await svc.LeaveAsync(itemId, Caller(me), Ip(h), ct)));

        // a manager lists and reads the plans of their reps; a rep can read their own by id
        var read = g.MapGroup("").RequireAuthorization(p => p.RequireAssertion(c => c.User.HasClaim("permission", Edit) || c.User.HasClaim("permission", Review)));
        read.MapGet("", async (string? status, Guid? repId, DateOnly? weekStart, int? skip, int? take, PlanService svc, ClaimsPrincipal me, CancellationToken ct) =>
            Result(await svc.ListAsync(new PlanQuery(status, repId, weekStart, skip ?? 0, take ?? 20), Caller(me), ct)));
        // the planned visits of everybody below the caller for one week
        read.MapGet("/team/{weekStart}", async (DateOnly weekStart, JoinService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.TeamAsync(weekStart, Caller(me), ct)));
        read.MapGet("/{id:guid}", async (Guid id, PlanService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.GetAsync(id, Caller(me), ct)));

        var review = g.MapGroup("").RequireAuthorization($"perm:{Review}");
        review.MapGet("/{id:guid}/options", async (Guid id, PlanService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.OptionsAsync(id, Caller(me), ct)));
        review.MapPost("/{id:guid}/approve", async (Guid id, ApproveRequest? body, PlanService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            Result(await svc.ApproveAsync(id, body ?? new ApproveRequest(null), Caller(me), Ip(h), ct)));
        review.MapPost("/{id:guid}/reject", async (Guid id, RejectRequest body, PlanService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            Result(await svc.RejectAsync(id, body, Caller(me), Ip(h), ct)));
    }
}
