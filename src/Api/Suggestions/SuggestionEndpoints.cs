using System.Security.Claims;
using AxilRep.Api.Admin;
using AxilRep.Api.Auth;
using AxilRep.Application.Admin;
using AxilRep.Application.Suggestions;

namespace AxilRep.Api.Suggestions;

/// <summary>Reps suggest changes to doctors and pharmacies; a reviewer approves or rejects them. Module "doctors".</summary>
public static class SuggestionEndpoints
{
    public const string Propose = "master_data.suggest", Review = "master_data.review";

    internal static SugCaller Caller(ClaimsPrincipal u) => new(
        Guid.TryParse(u.FindFirstValue("sub"), out var id) ? id : Guid.Empty, u.HasClaim("permission", Propose), u.HasClaim("permission", Review),
        u.FindAll(JwtTokenIssuer.ScopeClaim).Select(c => c.Value).ToList());

    private static IResult Result<T>(AdminResult<T> r) => r.Succeeded ? Results.Ok(r.Value) : r.Error switch
    {
        AdminError.NotFound => Results.NotFound(new { error = r.Message }),
        AdminError.Conflict => Results.Conflict(new { error = r.Message }),
        AdminError.Forbidden => Results.Json(new { error = r.Message }, statusCode: StatusCodes.Status403Forbidden),
        _ => Results.BadRequest(new { error = r.Message })
    };

    public static void MapSuggestionEndpoints(this WebApplication app)
    {
        var any = app.MapGroup("/master-data").WithTags("Data suggestions").RequireModule("doctors")
            .RequireAuthorization(p => p.RequireAssertion(c => c.User.HasClaim("permission", Propose) || c.User.HasClaim("permission", Review)));
        any.MapGet("/suggestions", async (string? entityType, string? status, Guid? entityId, int? skip, int? take, SuggestionService s, ClaimsPrincipal me, CancellationToken ct) =>
            Result(await s.ListAsync(new SuggestionQuery(entityType, status, entityId, skip ?? 0, take ?? 20), Caller(me), ct)));
        any.MapGet("/suggestions/{id:guid}", async (Guid id, SuggestionService s, ClaimsPrincipal me, CancellationToken ct) => Result(await s.GetAsync(id, Caller(me), ct)));
        any.MapGet("/suggestion-fields/{entityType}", (string entityType) => Results.Ok(SuggestionService.AllowedFields(entityType)));

        var rep = app.MapGroup("/master-data").WithTags("Data suggestions").RequireModule("doctors").RequireAuthorization($"perm:{Propose}");
        rep.MapPost("/suggestions", async (SuggestRequest r, SuggestionService s, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
        {
            var res = await s.SuggestAsync(r, Caller(me), h.Connection.RemoteIpAddress?.ToString(), ct);
            return res.Succeeded ? Results.Created($"/master-data/suggestions/{res.Value!.Id}", res.Value) : Result(res);
        });

        var rev = app.MapGroup("/master-data").WithTags("Data suggestions").RequireModule("doctors").RequireAuthorization($"perm:{Review}");
        rev.MapPost("/suggestions/{id:guid}/review", async (Guid id, ReviewRequest r, SuggestionService s, ClaimsPrincipal me, HttpContext h, CancellationToken ct) =>
            Result(await s.ReviewAsync(id, r, Caller(me), h.Connection.RemoteIpAddress?.ToString(), ct)));
        rev.MapPost("/codes/{entityType}", async (string entityType, SuggestionService s, ClaimsPrincipal me, CancellationToken ct) => Result(await s.NextCodeAsync(entityType, Caller(me), ct)));
    }
}
