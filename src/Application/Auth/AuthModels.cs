namespace AxilRep.Application.Auth;

/// <summary>A user with everything needed to issue a token: role codes, permission codes and scopes ("global" or "type:ref").</summary>
public sealed record UserAccount(
    Guid Id,
    string FullName,
    string? Email,
    string? Phone,
    string? PasswordHash,
    bool MustSetPassword,
    bool IsActive,
    string Locale,
    IReadOnlyList<string> Roles,
    IReadOnlyList<string> Permissions,
    IReadOnlyList<string> Scopes);

public sealed record TokenPair(string AccessToken, DateTimeOffset AccessTokenExpiresAt, string RefreshToken, DateTimeOffset RefreshTokenExpiresAt);

public enum AuthError
{
    InvalidCredentials,
    InvalidToken,
    WeakPassword
}

public sealed record AuthResult<T>(T? Value, AuthError? Error)
{
    public bool Succeeded => Error is null;
    public static AuthResult<T> Ok(T value) => new(value, null);
    public static AuthResult<T> Fail(AuthError error) => new(default, error);
}

public sealed class AuthOptions
{
    public const string SectionName = "Auth";

    public string JwtKey { get; set; } = "";
    public string Issuer { get; set; } = "axil-rep";
    public string Audience { get; set; } = "axil-rep";
    public int AccessTokenMinutes { get; set; } = 15;
    public int RefreshTokenDays { get; set; } = 30;
    /// <summary>Set/reset password link lifetime. Default 24 hours, single use. Configurable per company.</summary>
    public int PasswordLinkHours { get; set; } = 24;
    public int MinPasswordLength { get; set; } = 8;
    public int LoginRateLimitPerMinute { get; set; } = 10;
    /// <summary>Base URL used to build the password link sent by SMS.</summary>
    public string PublicBaseUrl { get; set; } = "http://localhost:4200";
}
