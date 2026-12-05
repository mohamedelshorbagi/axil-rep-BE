using System.Security.Claims;
using AxilRep.Application.Admin;
using AxilRep.Application.MasterData;

namespace AxilRep.Api.MasterData;

public static class MasterDataEndpoints
{
    private static readonly Dictionary<string, MasterList> Lists = new()
    {
        ["areas"] = MasterList.Areas,
        ["specialties"] = MasterList.Specialties,
        ["classes"] = MasterList.Classes,
        ["expense-types"] = MasterList.ExpenseTypes,
        ["product-lines"] = MasterList.ProductLines
    };

    private static Guid Actor(ClaimsPrincipal u) => Guid.TryParse(u.FindFirstValue("sub"), out var id) ? id : Guid.Empty;
    private static string? Ip(HttpContext h) => h.Connection.RemoteIpAddress?.ToString();

    private static IResult Fail(AdminError e, string message) => e switch
    {
        AdminError.NotFound => Results.NotFound(new { error = message }),
        AdminError.Conflict => Results.Conflict(new { error = message }),
        _ => Results.BadRequest(new { error = message })
    };

    public static void MapMasterDataEndpoints(this WebApplication app)
    {
        // Reading is for every signed-in user (drop-downs everywhere). Inactive rows are only visible to those who manage the lists.
        app.MapGet("/master/{list}", async (string list, string? kind, bool? includeInactive, MasterDataService svc, ClaimsPrincipal me, CancellationToken ct) =>
        {
            if (!Lists.TryGetValue(list, out var l)) return Results.NotFound();
            var canSeeInactive = me.HasClaim("permission", "master_data.manage");
            return Results.Ok(await svc.ListAsync(l, kind, (includeInactive ?? false) && canSeeInactive, ct));
        }).WithTags("Master data").RequireAuthorization();

        var g = app.MapGroup("/admin/master").WithTags("Master data").RequireAuthorization("perm:master_data.manage");

        g.MapPost("/{list}", async (string list, MasterInput r, MasterDataService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
        {
            if (!Lists.TryGetValue(list, out var l)) return Results.NotFound();
            var res = await svc.CreateAsync(l, r, Actor(me), Ip(h), ct);
            return res.Succeeded ? Results.Created($"/master/{list}", res.Value) : Fail(res.Error!.Value, res.Message!);
        });

        g.MapPut("/{list}/{id:guid}", async (string list, Guid id, MasterInput r, MasterDataService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
        {
            if (!Lists.TryGetValue(list, out var l)) return Results.NotFound();
            var res = await svc.UpdateAsync(l, id, r, Actor(me), Ip(h), ct);
            return res.Succeeded ? Results.Ok(res.Value) : Fail(res.Error!.Value, res.Message!);
        });

        g.MapDelete("/{list}/{id:guid}", async (string list, Guid id, MasterDataService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
        {
            if (!Lists.TryGetValue(list, out var l)) return Results.NotFound();
            var res = await svc.DeleteAsync(l, id, Actor(me), Ip(h), ct);
            return res.Succeeded ? Results.NoContent() : Fail(res.Error!.Value, res.Message!);
        });
    }
}
