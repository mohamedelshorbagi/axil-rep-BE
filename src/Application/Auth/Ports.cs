using AxilRep.Domain.Identity;

namespace AxilRep.Application.Auth;

public interface IPasswordHasher
{
    string Hash(string password);
    bool Verify(string hash, string password);
}

public interface ITokenIssuer
{
    (string Token, DateTimeOffset ExpiresAt) IssueAccessToken(UserAccount user, DateTimeOffset now);
}

/// <summary>Persistence port for the identity tables owned by axil-rep-DB.</summary>
public interface IAuthStore
{
    /// <summary>Finds a user by e-mail (case-insensitive) or phone.</summary>
    Task<UserAccount?> FindUserAsync(string identifier, CancellationToken ct = default);
    Task<UserAccount?> GetUserAsync(Guid id, CancellationToken ct = default);
    Task SetLastLoginAsync(Guid userId, DateTimeOffset at, CancellationToken ct = default);

    Task AddRefreshSessionAsync(RefreshSession session, CancellationToken ct = default);
    Task<RefreshSession?> FindRefreshSessionAsync(string tokenHash, CancellationToken ct = default);
    /// <summary>Marks <paramref name="old"/> revoked and replaced, and stores <paramref name="next"/>, in one transaction.</summary>
    Task RotateRefreshSessionAsync(RefreshSession old, RefreshSession next, DateTimeOffset at, CancellationToken ct = default);
    Task RevokeFamilyAsync(Guid familyId, DateTimeOffset at, CancellationToken ct = default);

    Task AddPasswordTokenAsync(PasswordToken token, CancellationToken ct = default);
    Task<PasswordToken?> FindPasswordTokenAsync(string tokenHash, CancellationToken ct = default);
    /// <summary>Sets the password hash, clears must_set_password, marks the token used and revokes every refresh session of the user, in one transaction.</summary>
    Task CompletePasswordSetAsync(Guid userId, string passwordHash, PasswordToken token, DateTimeOffset at, CancellationToken ct = default);
}
