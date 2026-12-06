using System.Security.Claims;
using AxilRep.Api.Admin;
using AxilRep.Api.Orders;
using AxilRep.Application.Admin;
using AxilRep.Application.Notifications;

namespace AxilRep.Api.Notifications;

/// <summary>The three SMS switches of a pharmacy, edited by the tele sales desk.</summary>
public static class PharmacySmsEndpoints
{
    public static void MapPharmacySmsEndpoints(this WebApplication app)
    {
        var g = app.MapGroup("/pharmacies/{id:guid}/sms-switches").WithTags("Pharmacy SMS")
            .RequireAuthorization($"perm:{OrderEndpoints.Desk}").RequireModule("orders");

        g.MapGet("", async (Guid id, PharmacySmsSwitchService svc, CancellationToken ct) => Result(await svc.GetAsync(id, ct)));
        g.MapPut("", async (Guid id, PharmacySmsSwitches body, PharmacySmsSwitchService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            Result(await svc.SetAsync(id, body, Guid.TryParse(me.FindFirstValue("sub"), out var u) ? u : Guid.Empty, h.Connection.RemoteIpAddress?.ToString(), ct)));
    }

    private static IResult Result<T>(AdminResult<T> r) => r.Succeeded ? Results.Ok(r.Value)
        : r.Error == AdminError.NotFound ? Results.NotFound(new { error = r.Message }) : Results.BadRequest(new { error = r.Message });
}
