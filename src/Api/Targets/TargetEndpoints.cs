using System.Security.Claims;
using AxilRep.Api.Admin;
using AxilRep.Api.Auth;
using AxilRep.Application.Admin;
using AxilRep.Application.Targets;

namespace AxilRep.Api.Targets;

/// <summary>Rep targets (manager sets, rep reads own) and expense claims (rep submits, manager decides).</summary>
public static class TargetEndpoints
{
    public const string TargetsView = "targets.view", TargetsManage = "targets.manage", ExpenseSubmit = "expenses.submit", ExpenseApprove = "expenses.approve";

    private static TargetCaller Caller(ClaimsPrincipal u, string managePermission) => new(
        Guid.TryParse(u.FindFirstValue("sub"), out var id) ? id : Guid.Empty,
        u.HasClaim("permission", managePermission),
        u.FindAll(JwtTokenIssuer.ScopeClaim).Select(c => c.Value).ToList());

    private static string? Ip(HttpContext h) => h.Connection.RemoteIpAddress?.ToString();

    private static IResult Result<T>(AdminResult<T> r) => r.Succeeded ? Results.Ok(r.Value) : r.Error switch
    {
        AdminError.NotFound => Results.NotFound(new { error = r.Message }),
        AdminError.Conflict => Results.Conflict(new { error = r.Message }),
        AdminError.Forbidden => Results.Json(new { error = r.Message }, statusCode: StatusCodes.Status403Forbidden),
        _ => Results.BadRequest(new { error = r.Message })
    };

    public static void MapTargetEndpoints(this WebApplication app)
    {
        var t = app.MapGroup("/targets").WithTags("Targets").RequireAuthorization().RequireModule("targets");
        var tAny = t.MapGroup("").RequireAuthorization(p => p.RequireAssertion(c => c.User.HasClaim("permission", TargetsView) || c.User.HasClaim("permission", TargetsManage)));
        tAny.MapGet("", async (string? from, string? to, Guid? repId, TargetService svc, ClaimsPrincipal me, CancellationToken ct) =>
            TargetService.TryDay(from, out var f) && TargetService.TryDay(to, out var e)
                ? Result(await svc.ReportAsync(f, e, repId, Caller(me, TargetsManage), ct))
                : Results.BadRequest(new { error = "Give from and to as yyyy-MM-dd." }));
        var tm = t.MapGroup("").RequireAuthorization($"perm:{TargetsManage}");
        tm.MapPut("", async (SetTargetRequest r, TargetService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) => Result(await svc.SetAsync(r, Caller(me, TargetsManage), Ip(h), ct)));
        tm.MapPost("/preview", async (TargetUploadRequest r, TargetService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.PreviewAsync(r, Caller(me, TargetsManage), ct)));
        tm.MapPost("/upload", async (TargetUploadRequest r, TargetService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) => Result(await svc.ImportAsync(r, Caller(me, TargetsManage), Ip(h), ct)));

        var e = app.MapGroup("/expenses").WithTags("Expenses").RequireAuthorization().RequireModule("targets");
        var eAny = e.MapGroup("").RequireAuthorization(p => p.RequireAssertion(c => c.User.HasClaim("permission", ExpenseSubmit) || c.User.HasClaim("permission", ExpenseApprove)));
        eAny.MapGet("", async (string? status, Guid? repId, DateOnly? from, DateOnly? to, int? skip, int? take, ExpenseService svc, ClaimsPrincipal me, CancellationToken ct) =>
            Result(await svc.ListAsync(new ExpenseQuery(status, repId, from, to, skip ?? 0, take ?? 20), Caller(me, ExpenseApprove), ct)));
        eAny.MapGet("/{id:guid}", async (Guid id, ExpenseService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.GetAsync(id, Caller(me, ExpenseApprove), ct)));
        e.MapPost("", async (ExpenseInput r, ExpenseService svc, ClaimsPrincipal me, TimeProvider clock, HttpContext h, CancellationToken ct) =>
        {
            var res = await svc.SubmitAsync(r, Caller(me, ExpenseApprove), DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime), Ip(h), ct);
            return res.Succeeded ? Results.Created($"/expenses/{res.Value!.Id}", res.Value) : Result(res);
        }).RequireAuthorization($"perm:{ExpenseSubmit}");
        e.MapPost("/{id:guid}/decision", async (Guid id, DecideExpenseRequest r, ExpenseService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            Result(await svc.DecideAsync(id, r, Caller(me, ExpenseApprove), Ip(h), ct))).RequireAuthorization($"perm:{ExpenseApprove}");
    }
}
