using System.Security.Claims;
using AxilRep.Application.Auth;

namespace AxilRep.Api.Auth;

public sealed record LoginRequest(string Identifier, string Password);
public sealed record RefreshRequest(string RefreshToken);
public sealed record SetPasswordRequest(string Token, string NewPassword);
public sealed record ResetRequest(string Identifier);

public static class AuthEndpoints
{
    public const string LoginRateLimitPolicy = "login";

    public static void MapAuthEndpoints(this WebApplication app)
    {
        var g = app.MapGroup("/auth").WithTags("Auth");

        g.MapPost("/login", async (LoginRequest r, AuthService auth, HttpContext http, CancellationToken ct) =>
        {
            var result = await auth.LoginAsync(r.Identifier, r.Password, http.Request.Headers.UserAgent.ToString(), ct);
            return result.Succeeded ? Results.Ok(result.Value) : Results.Problem(statusCode: 401, title: "Invalid credentials");
        }).RequireRateLimiting(LoginRateLimitPolicy).AllowAnonymous();

        g.MapPost("/refresh", async (RefreshRequest r, AuthService auth, CancellationToken ct) =>
        {
            var result = await auth.RefreshAsync(r.RefreshToken, ct);
            return result.Succeeded ? Results.Ok(result.Value) : Results.Problem(statusCode: 401, title: "Invalid refresh token");
        }).AllowAnonymous();

        g.MapPost("/logout", async (RefreshRequest r, AuthService auth, CancellationToken ct) =>
        {
            await auth.LogoutAsync(r.RefreshToken, ct);
            return Results.NoContent();
        }).AllowAnonymous();

        g.MapPost("/password/reset-request", async (ResetRequest r, AuthService auth, CancellationToken ct) =>
        {
            await auth.RequestPasswordResetAsync(r.Identifier, ct);
            return Results.Accepted(); // same answer whether or not the account exists
        }).RequireRateLimiting(LoginRateLimitPolicy).AllowAnonymous();

        g.MapPost("/password/set", async (SetPasswordRequest r, AuthService auth, CancellationToken ct) =>
        {
            var result = await auth.SetPasswordAsync(r.Token, r.NewPassword, ct);
            return result.Error switch
            {
                null => Results.NoContent(),
                AuthError.WeakPassword => Results.Problem(statusCode: 400, title: "Password is too weak"),
                _ => Results.Problem(statusCode: 400, title: "The link is invalid, used or expired")
            };
        }).AllowAnonymous();

        app.MapGet("/me", (ClaimsPrincipal user) => Results.Ok(new
        {
            id = user.FindFirstValue("sub"),
            name = user.FindFirstValue("name"),
            locale = user.FindFirstValue("locale"),
            roles = user.FindAll(JwtTokenIssuer.RoleClaim).Select(c => c.Value),
            permissions = user.FindAll(JwtTokenIssuer.PermissionClaim).Select(c => c.Value),
            scopes = user.FindAll(JwtTokenIssuer.ScopeClaim).Select(c => c.Value)
        })).RequireAuthorization().WithTags("Auth");
    }
}
