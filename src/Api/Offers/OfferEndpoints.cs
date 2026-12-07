using System.Security.Claims;
using AxilRep.Api.Admin;
using AxilRep.Api.Auth;
using AxilRep.Application.Admin;
using AxilRep.Application.Offers;

namespace AxilRep.Api.Offers;

/// <summary>Offers: the manager drafts, previews, sends and cancels; a pharmacy reads what is running for it.</summary>
public static class OfferEndpoints
{
    public const string OffersManage = "offers.manage";

    private static OfferCaller Caller(ClaimsPrincipal u) => new(
        Guid.TryParse(u.FindFirstValue("sub"), out var id) ? id : Guid.Empty, u.HasClaim("permission", OffersManage),
        u.FindAll(JwtTokenIssuer.ScopeClaim).Select(c => c.Value).ToList());

    private static string? Ip(HttpContext h) => h.Connection.RemoteIpAddress?.ToString();

    private static IResult Result<T>(AdminResult<T> r) => r.Succeeded ? Results.Ok(r.Value) : r.Error switch
    {
        AdminError.NotFound => Results.NotFound(new { error = r.Message }),
        AdminError.Conflict => Results.Conflict(new { error = r.Message }),
        AdminError.Forbidden => Results.Json(new { error = r.Message }, statusCode: StatusCodes.Status403Forbidden),
        _ => Results.BadRequest(new { error = r.Message })
    };

    public static void MapOfferEndpoints(this WebApplication app)
    {
        // the pharmacy: offers running now
        app.MapGet("/offers/active", async (OfferService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.ActiveAsync(Caller(me), ct)))
            .WithTags("Offers").RequireAuthorization().RequireModule("offers");

        var g = app.MapGroup("/desk/offers").WithTags("Offers").RequireAuthorization($"perm:{OffersManage}").RequireModule("offers");
        g.MapGet("", async (string? status, OfferService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.ListAsync(status, Caller(me), ct)));
        g.MapGet("/{id:guid}", async (Guid id, OfferService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.GetAsync(id, Caller(me), ct)));
        g.MapPost("", async (OfferInput r, OfferService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
        {
            var res = await svc.CreateAsync(r, Caller(me), Ip(h), ct);
            return res.Succeeded ? Results.Created($"/desk/offers/{res.Value!.Id}", res.Value) : Result(res);
        });
        g.MapPut("/{id:guid}", async (Guid id, OfferInput r, OfferService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) => Result(await svc.UpdateAsync(id, r, Caller(me), Ip(h), ct)));
        g.MapDelete("/{id:guid}", async (Guid id, OfferService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
        {
            var res = await svc.DeleteAsync(id, Caller(me), Ip(h), ct);
            return res.Succeeded ? Results.NoContent() : Result(res);
        });
        g.MapGet("/{id:guid}/preview", async (Guid id, OfferService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.PreviewAsync(id, Caller(me), ct)));
        g.MapPost("/{id:guid}/send", async (Guid id, OfferService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) => Result(await svc.SendAsync(id, Caller(me), Ip(h), ct)));
        g.MapPost("/{id:guid}/cancel", async (Guid id, OfferService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) => Result(await svc.CancelAsync(id, Caller(me), Ip(h), ct)));
    }
}
