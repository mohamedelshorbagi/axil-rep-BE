using System.Security.Claims;
using AxilRep.Application.Admin;
using AxilRep.Application.Config;
using AxilRep.Application.Providers;

namespace AxilRep.Api.Admin;

public sealed record ActiveRequest(bool Enabled);
public sealed record ManagerRequest(Guid? ManagerId);
public sealed record CodesRequest(IReadOnlyList<string> Codes);
public sealed record ScopesRequest(IReadOnlyList<ScopeInput> Scopes);

public static class AdminEndpoints
{
    private static Guid Actor(ClaimsPrincipal u) => Guid.TryParse(u.FindFirstValue("sub"), out var id) ? id : Guid.Empty;
    private static string? Ip(HttpContext h) => h.Connection.RemoteIpAddress?.ToString();

    private static IResult ToResult<T>(AdminResult<T> r) => r.Succeeded ? Results.Ok(r.Value) : Fail(r.Error!.Value, r.Message!);

    private static IResult Fail(AdminError e, string message) => e switch
    {
        AdminError.NotFound => Results.NotFound(new { error = message }),
        AdminError.Conflict => Results.Conflict(new { error = message }),
        _ => Results.BadRequest(new { error = message })
    };

    public static void MapAdminEndpoints(this WebApplication app)
    {
        var users = app.MapGroup("/admin/users").WithTags("Admin").RequireAuthorization("perm:users.manage");

        users.MapGet("/", async (AdminService svc, string? search, bool? active, int? skip, int? take, CancellationToken ct) =>
            Results.Ok(await svc.ListUsersAsync(search, active, skip ?? 0, take ?? 50, ct)));

        users.MapGet("/{id:guid}", async (Guid id, AdminService svc, CancellationToken ct) =>
            await svc.GetUserAsync(id, ct) is { } u ? Results.Ok(u) : Results.NotFound());

        users.MapPost("/", async (CreateUserRequest r, AdminService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
        {
            var res = await svc.CreateUserAsync(r, Actor(me), Ip(h), ct);
            return res.Succeeded ? Results.Created($"/admin/users/{res.Value!.User.Id}", res.Value) : Fail(res.Error!.Value, res.Message!);
        });

        users.MapPut("/{id:guid}", async (Guid id, UpdateUserRequest r, AdminService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            ToResult(await svc.UpdateUserAsync(id, r, Actor(me), Ip(h), ct)));

        users.MapPut("/{id:guid}/roles", async (Guid id, CodesRequest r, AdminService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            ToResult(await svc.SetRolesAsync(id, r.Codes ?? [], Actor(me), Ip(h), ct)));

        users.MapPut("/{id:guid}/scopes", async (Guid id, ScopesRequest r, AdminService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            ToResult(await svc.SetScopesAsync(id, r.Scopes ?? [], Actor(me), Ip(h), ct)));

        users.MapPut("/{id:guid}/active", async (Guid id, ActiveRequest r, AdminService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            ToResult(await svc.SetActiveAsync(id, r.Enabled, Actor(me), Ip(h), ct)));

        users.MapPost("/{id:guid}/password-link", async (Guid id, AdminService svc, IAuditWriter audit, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
        {
            var res = await svc.ResendPasswordLinkAsync(id, Actor(me), Ip(h), audit, ct);
            return res.Succeeded ? Results.NoContent() : Fail(res.Error!.Value, res.Message!);
        });

        // Who reports to whom. Separate from users.manage so it can be given to a role on its own.
        var hierarchy = app.MapGroup("/admin/hierarchy").WithTags("Admin");

        hierarchy.MapGet("/", async (AdminService svc, CancellationToken ct) => Results.Ok(await svc.ListHierarchyAsync(ct)))
            .RequireAuthorization("perm:hierarchy.view");
        hierarchy.MapPut("/{id:guid}/manager", async (Guid id, ManagerRequest r, AdminService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            ToResult(await svc.SetManagerAsync(id, r.ManagerId, Actor(me), Ip(h), ct)))
            .RequireAuthorization("perm:hierarchy.manage");

        var roles = app.MapGroup("/admin").WithTags("Admin").RequireAuthorization("perm:roles.manage");

        roles.MapGet("/roles", async (AdminService svc, CancellationToken ct) => Results.Ok(await svc.ListRolesAsync(ct)));
        roles.MapGet("/permissions", async (AdminService svc, CancellationToken ct) => Results.Ok(await svc.ListPermissionsAsync(ct)));
        roles.MapPut("/roles/{id:guid}/permissions", async (Guid id, CodesRequest r, AdminService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            ToResult(await svc.SetRolePermissionsAsync(id, r.Codes ?? [], Actor(me), Ip(h), ct)));

        var modules = app.MapGroup("/admin/modules").WithTags("Admin").RequireAuthorization("perm:modules.manage");

        modules.MapGet("/", async (CompanyConfigService cfg, CancellationToken ct) => Results.Ok(await cfg.GetModulesAsync(ct)));
        modules.MapPut("/{code}", async (string code, ActiveRequest r, CompanyConfigService cfg, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            await cfg.SetModuleEnabledAsync(code, r.Enabled, Actor(me), Ip(h), ct)
                ? Results.NoContent() : Results.NotFound(new { error = "Module not found" }));

        // Provider set-up per company. Keys are write-only: the responses say whether one is set and show its last four characters, never the key.
        var providers = app.MapGroup("/admin/providers").WithTags("Admin").RequireAuthorization("perm:modules.manage");

        providers.MapGet("/maps", async (MapsProviderService maps, CancellationToken ct) => Results.Ok(await maps.GetAsync(ct)));
        providers.MapPut("/maps", async (MapsProviderInput r, MapsProviderService maps, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            ToResult(await maps.SetAsync(r, Actor(me), Ip(h), ct)));
        providers.MapPost("/maps/test", async (MapsProviderInput? r, MapsProviderService maps, CancellationToken ct) =>
            ToResult(await maps.TestAsync(r, ct)));

        app.MapGet("/admin/audit", async (AdminService svc, string? entityType, string? entityId, Guid? actor, string? action,
                DateTimeOffset? from, DateTimeOffset? to, int? skip, int? take, CancellationToken ct) =>
            Results.Ok(await svc.QueryAuditAsync(new AuditQuery(entityType, entityId, actor, action, from, to, skip ?? 0, take ?? 50), ct)))
            .WithTags("Admin").RequireAuthorization("perm:audit.view");
    }
}
