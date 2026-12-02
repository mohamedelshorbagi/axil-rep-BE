using AxilRep.Application.Auth;
using AxilRep.Domain.Identity;

namespace AxilRep.Tests.Support;

public sealed class TestClock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
}

public sealed class FakeTokenIssuer : ITokenIssuer
{
    public (string Token, DateTimeOffset ExpiresAt) IssueAccessToken(UserAccount user, DateTimeOffset now) =>
        ($"access-{user.Id}", now.AddMinutes(15));
}

/// <summary>In-memory IAuthStore with the same rules as the SQL (single use tokens, conditional rotation).</summary>
public sealed class FakeAuthStore : IAuthStore
{
    public List<UserAccount> Users { get; } = [];
    public List<RefreshSession> Sessions { get; } = [];
    public List<PasswordToken> Tokens { get; } = [];

    public Task<UserAccount?> FindUserAsync(string identifier, CancellationToken ct = default) =>
        Task.FromResult(Users.FirstOrDefault(u =>
            string.Equals(u.Email, identifier, StringComparison.OrdinalIgnoreCase) || u.Phone == identifier));

    public Task<UserAccount?> GetUserAsync(Guid id, CancellationToken ct = default) =>
        Task.FromResult(Users.FirstOrDefault(u => u.Id == id));

    public Task SetLastLoginAsync(Guid userId, DateTimeOffset at, CancellationToken ct = default) => Task.CompletedTask;

    public Task AddRefreshSessionAsync(RefreshSession session, CancellationToken ct = default)
    {
        Sessions.Add(session);
        return Task.CompletedTask;
    }

    public Task<RefreshSession?> FindRefreshSessionAsync(string tokenHash, CancellationToken ct = default) =>
        Task.FromResult(Sessions.FirstOrDefault(s => s.TokenHash == tokenHash));

    public Task RotateRefreshSessionAsync(RefreshSession old, RefreshSession next, DateTimeOffset at, CancellationToken ct = default)
    {
        if (old.RevokedAt is not null) throw new InvalidOperationException("Refresh token was already used.");
        old.RevokedAt = at;
        old.ReplacedBy = next.Id;
        Sessions.Add(next);
        return Task.CompletedTask;
    }

    public Task RevokeFamilyAsync(Guid familyId, DateTimeOffset at, CancellationToken ct = default)
    {
        foreach (var s in Sessions.Where(s => s.FamilyId == familyId && s.RevokedAt is null)) s.RevokedAt = at;
        return Task.CompletedTask;
    }

    public Task AddPasswordTokenAsync(PasswordToken token, CancellationToken ct = default)
    {
        Tokens.Add(token);
        return Task.CompletedTask;
    }

    public Task<PasswordToken?> FindPasswordTokenAsync(string tokenHash, CancellationToken ct = default) =>
        Task.FromResult(Tokens.FirstOrDefault(t => t.TokenHash == tokenHash));

    public Task CompletePasswordSetAsync(Guid userId, string passwordHash, PasswordToken token, DateTimeOffset at, CancellationToken ct = default)
    {
        if (token.UsedAt is not null) throw new InvalidOperationException("Password token was already used.");
        token.UsedAt = at;
        var i = Users.FindIndex(u => u.Id == userId);
        Users[i] = Users[i] with { PasswordHash = passwordHash, MustSetPassword = false };
        foreach (var s in Sessions.Where(s => s.UserId == userId && s.RevokedAt is null)) s.RevokedAt = at;
        return Task.CompletedTask;
    }
}
