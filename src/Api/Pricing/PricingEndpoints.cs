using System.Security.Claims;
using AxilRep.Application.Admin;
using AxilRep.Application.Pricing;

namespace AxilRep.Api.Pricing;

public sealed record RuleValueRequest(decimal Value);

public static class PricingEndpoints
{
    public static void MapPricingEndpoints(this WebApplication app)
    {
        var g = app.MapGroup("/admin/pricing-rules").WithTags("Pricing").RequireAuthorization("perm:pricing.manage");

        g.MapGet("/", async (PricingService svc, CancellationToken ct) => Results.Ok(await svc.ListAsync(ct)));

        g.MapPut("/{key}", async (string key, RuleValueRequest r, PricingService svc, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
        {
            var actor = Guid.TryParse(me.FindFirstValue("sub"), out var id) ? id : Guid.Empty;
            var res = await svc.UpdateAsync(key, r.Value, actor, h.Connection.RemoteIpAddress?.ToString(), ct);
            return res.Succeeded ? Results.Ok(res.Value) : res.Error switch
            {
                AdminError.NotFound => Results.NotFound(new { error = res.Message }),
                _ => Results.BadRequest(new { error = res.Message })
            };
        });
    }
}
