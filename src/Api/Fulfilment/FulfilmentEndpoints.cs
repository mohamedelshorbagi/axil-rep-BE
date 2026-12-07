using System.Security.Claims;
using AxilRep.Api.Admin;
using AxilRep.Application.Admin;
using AxilRep.Api.Print;
using AxilRep.Application.Fulfilment;
using AxilRep.Application.Print;

namespace AxilRep.Api.Fulfilment;

public static class FulfilmentEndpoints
{
    private const string Module = "warehouse";
    public const string Manage = "fulfilment.manage";

    private static Guid Actor(ClaimsPrincipal u) => Guid.TryParse(u.FindFirstValue("sub"), out var id) ? id : Guid.Empty;

    private static IResult Fail(AdminError e, string message) => e switch
    {
        AdminError.NotFound => Results.NotFound(new { error = message }),
        AdminError.Conflict => Results.Conflict(new { error = message }),
        AdminError.Forbidden => Results.Json(new { error = message }, statusCode: StatusCodes.Status403Forbidden),
        _ => Results.BadRequest(new { error = message })
    };

    private static IResult Result<T>(AdminResult<T> r) => r.Succeeded ? Results.Ok(r.Value) : Fail(r.Error!.Value, r.Message!);

    public static void MapFulfilmentEndpoints(this WebApplication app)
    {
        app.MapGet("/fulfilment/delivery-reps", async (FulfilmentService svc, CancellationToken ct) => Results.Ok(await svc.DeliveryRepsAsync(ct)))
            .WithTags("Fulfilment").RequireAuthorization($"perm:{Manage}").RequireModule(Module);
        var g = app.MapGroup("/fulfilment/orders").WithTags("Fulfilment").RequireAuthorization($"perm:{Manage}").RequireModule(Module);

        g.MapGet("", async (string? status, int? skip, int? take, FulfilmentService svc, CancellationToken ct) => Result(await svc.QueueAsync(status, skip, take, ct)));
        g.MapGet("/{id:guid}", async (Guid id, FulfilmentService svc, CancellationToken ct) => Result(await svc.GetAsync(id, ct)));
        g.MapGet("/{id:guid}/print", async (Guid id, string? lang, PrintService svc, HttpContext h, CancellationToken ct) => PrintResults.Of(h, await svc.PickingSlipAsync(id, lang, ct)));
        g.MapPost("/{id:guid}/prepare", async (Guid id, FulfilmentService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.PrepareAsync(id, Actor(me), ct)));
        g.MapPost("/{id:guid}/short-pick", async (Guid id, ShortPickRequest r, FulfilmentService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.ShortPickAsync(id, r, Actor(me), ct)));
        g.MapPost("/{id:guid}/dispatch", async (Guid id, DispatchRequest r, FulfilmentService svc, ClaimsPrincipal me, CancellationToken ct) => Result(await svc.DispatchAsync(id, r, Actor(me), ct)));
    }
}
