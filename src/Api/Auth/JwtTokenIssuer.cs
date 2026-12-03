using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using AxilRep.Application.Auth;
using Microsoft.IdentityModel.Tokens;

namespace AxilRep.Api.Auth;

/// <summary>Issues short-lived JWT access tokens. Roles, permissions and scopes travel as claims.</summary>
public sealed class JwtTokenIssuer(AuthOptions options) : ITokenIssuer
{
    public const string RoleClaim = "role";
    public const string PermissionClaim = "permission";
    public const string ScopeClaim = "scope";

    public static SymmetricSecurityKey Key(AuthOptions o) => new(Encoding.UTF8.GetBytes(o.JwtKey));

    public (string Token, DateTimeOffset ExpiresAt) IssueAccessToken(UserAccount user, DateTimeOffset now)
    {
        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
            new(JwtRegisteredClaimNames.Name, user.FullName),
            new("locale", user.Locale)
        };
        claims.AddRange(user.Roles.Select(r => new Claim(RoleClaim, r)));
        claims.AddRange(user.Permissions.Select(p => new Claim(PermissionClaim, p)));
        claims.AddRange(user.Scopes.Select(s => new Claim(ScopeClaim, s)));

        var expires = now.AddMinutes(options.AccessTokenMinutes);
        var token = new JwtSecurityToken(
            options.Issuer, options.Audience, claims,
            notBefore: now.UtcDateTime, expires: expires.UtcDateTime,
            signingCredentials: new SigningCredentials(Key(options), SecurityAlgorithms.HmacSha256));
        return (new JwtSecurityTokenHandler().WriteToken(token), expires);
    }
}
