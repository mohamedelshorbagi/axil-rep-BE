using System.Security.Cryptography;
using AxilRep.Application.Sms;
using AxilRep.Domain.Identity;
using AxilRep.Domain.Sms;

namespace AxilRep.Application.Auth;

public sealed class AuthService(
    IAuthStore store,
    IPasswordHasher hasher,
    ITokenIssuer issuer,
    SmsService sms,
    AuthOptions options,
    TimeProvider clock)
{
    // Used to spend similar time when the user does not exist, so timing does not reveal valid accounts.
    private readonly string _dummyHash = hasher.Hash(Guid.NewGuid().ToString("N"));

    public async Task<AuthResult<TokenPair>> LoginAsync(string identifier, string password, string? deviceInfo, CancellationToken ct = default)
    {
        var user = string.IsNullOrWhiteSpace(identifier) ? null : await store.FindUserAsync(identifier.Trim(), ct);
        if (user is null || user.PasswordHash is null)
        {
            hasher.Verify(_dummyHash, password ?? "");
            return AuthResult<TokenPair>.Fail(AuthError.InvalidCredentials);
        }

        if (!hasher.Verify(user.PasswordHash, password ?? "") || !user.IsActive)
            return AuthResult<TokenPair>.Fail(AuthError.InvalidCredentials);

        var now = clock.GetUtcNow();
        await store.SetLastLoginAsync(user.Id, now, ct);
        return AuthResult<TokenPair>.Ok(await IssueNewFamilyAsync(user, deviceInfo, now, ct));
    }

    /// <summary>Rotates a refresh token. Presenting an already-used token revokes the whole family (theft signal).</summary>
    public async Task<AuthResult<TokenPair>> RefreshAsync(string refreshToken, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(refreshToken))
            return AuthResult<TokenPair>.Fail(AuthError.InvalidToken);

        var now = clock.GetUtcNow();
        var session = await store.FindRefreshSessionAsync(TokenHasher.Hash(refreshToken), ct);
        if (session is null || session.ExpiresAt <= now)
            return AuthResult<TokenPair>.Fail(AuthError.InvalidToken);

        if (session.RevokedAt is not null)
        {
            await store.RevokeFamilyAsync(session.FamilyId, now, ct);
            return AuthResult<TokenPair>.Fail(AuthError.InvalidToken);
        }

        var user = await store.GetUserAsync(session.UserId, ct);
        if (user is null || !user.IsActive)
            return AuthResult<TokenPair>.Fail(AuthError.InvalidToken);

        var rawNext = TokenHasher.NewToken();
        var next = new RefreshSession
        {
            UserId = user.Id,
            FamilyId = session.FamilyId,
            TokenHash = TokenHasher.Hash(rawNext),
            IssuedAt = now,
            ExpiresAt = now.AddDays(options.RefreshTokenDays),
            DeviceInfo = session.DeviceInfo
        };
        await store.RotateRefreshSessionAsync(session, next, now, ct);

        var (access, accessExpires) = issuer.IssueAccessToken(user, now);
        return AuthResult<TokenPair>.Ok(new TokenPair(access, accessExpires, rawNext, next.ExpiresAt));
    }

    public async Task LogoutAsync(string refreshToken, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(refreshToken)) return;
        var session = await store.FindRefreshSessionAsync(TokenHasher.Hash(refreshToken), ct);
        if (session is not null)
            await store.RevokeFamilyAsync(session.FamilyId, clock.GetUtcNow(), ct);
    }

    /// <summary>Creates a link token for a user (first password or reset). Returns the raw token for building the link.</summary>
    public async Task<string> CreatePasswordLinkAsync(Guid userId, string purpose, CancellationToken ct = default)
    {
        var now = clock.GetUtcNow();
        var raw = TokenHasher.NewToken();
        await store.AddPasswordTokenAsync(new PasswordToken
        {
            UserId = userId,
            Purpose = purpose,
            TokenHash = TokenHasher.Hash(raw),
            CreatedAt = now,
            ExpiresAt = now.AddHours(options.PasswordLinkHours)
        }, ct);
        return raw;
    }

    /// <summary>
    /// Starts a reset. Always completes the same way whether or not the account exists (no account enumeration).
    /// The link goes by SMS to the user's phone; the SMS is always sent (the per-pharmacy switches never apply to password links).
    /// </summary>
    public async Task RequestPasswordResetAsync(string identifier, CancellationToken ct = default)
    {
        var user = string.IsNullOrWhiteSpace(identifier) ? null : await store.FindUserAsync(identifier.Trim(), ct);
        if (user is null) return;
        await SendPasswordLinkAsync(user, PasswordPurpose.ResetPassword, ct);
    }

    /// <summary>Creates a single-use link and sends it by SMS. False when the user is inactive or has no phone (no e-mail channel yet).</summary>
    public async Task<bool> SendPasswordLinkAsync(UserAccount user, string purpose, CancellationToken ct = default)
    {
        if (!user.IsActive || user.Phone is null) return false;

        var raw = await CreatePasswordLinkAsync(user.Id, purpose, ct);
        var link = $"{options.PublicBaseUrl.TrimEnd('/')}/set-password?token={Uri.EscapeDataString(raw)}";
        await sms.SendAsync(new SmsMessage
        {
            RecipientPhone = user.Phone,
            UserId = user.Id,
            EventType = "password_link",
            Language = user.Locale,
            Body = link
        }, ct);
        return true;
    }

    public async Task<AuthResult<bool>> SetPasswordAsync(string token, string newPassword, CancellationToken ct = default)
    {
        if (!IsStrongEnough(newPassword))
            return AuthResult<bool>.Fail(AuthError.WeakPassword);

        var now = clock.GetUtcNow();
        var stored = string.IsNullOrWhiteSpace(token) ? null : await store.FindPasswordTokenAsync(TokenHasher.Hash(token), ct);
        if (stored is null || stored.UsedAt is not null || stored.ExpiresAt <= now)
            return AuthResult<bool>.Fail(AuthError.InvalidToken);

        await store.CompletePasswordSetAsync(stored.UserId, hasher.Hash(newPassword), stored, now, ct);
        return AuthResult<bool>.Ok(true);
    }

    public bool IsStrongEnough(string? password) =>
        password is not null && password.Length >= options.MinPasswordLength
        && password.Any(char.IsLetter) && password.Any(char.IsDigit);

    private async Task<TokenPair> IssueNewFamilyAsync(UserAccount user, string? deviceInfo, DateTimeOffset now, CancellationToken ct)
    {
        var raw = TokenHasher.NewToken();
        var session = new RefreshSession
        {
            UserId = user.Id,
            FamilyId = Guid.NewGuid(),
            TokenHash = TokenHasher.Hash(raw),
            IssuedAt = now,
            ExpiresAt = now.AddDays(options.RefreshTokenDays),
            DeviceInfo = deviceInfo
        };
        await store.AddRefreshSessionAsync(session, ct);
        var (access, accessExpires) = issuer.IssueAccessToken(user, now);
        return new TokenPair(access, accessExpires, raw, session.ExpiresAt);
    }
}

public static class TokenHasher
{
    public static string NewToken() => Base64Url(RandomNumberGenerator.GetBytes(32));

    public static string Hash(string token) => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
