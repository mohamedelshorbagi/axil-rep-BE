using AxilRep.Application.Sms;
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

public sealed class FakeNotificationStore : AxilRep.Application.Notifications.INotificationStore
{
    public List<AxilRep.Domain.Notifications.Notification> Notifications { get; } = [];
    public List<AxilRep.Domain.Notifications.DeviceToken> Devices { get; } = [];

    public Task AddAsync(AxilRep.Domain.Notifications.Notification n, CancellationToken ct = default)
    {
        Notifications.Add(n);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<AxilRep.Domain.Notifications.Notification>> ListForUserAsync(Guid userId, bool unreadOnly, int take, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<AxilRep.Domain.Notifications.Notification>>(Notifications
            .Where(n => n.UserId == userId && (!unreadOnly || n.ReadAt is null)).OrderByDescending(n => n.CreatedAt).Take(take).ToList());

    public Task<int> CountUnreadAsync(Guid userId, CancellationToken ct = default) =>
        Task.FromResult(Notifications.Count(n => n.UserId == userId && n.ReadAt is null));

    public Task<bool> MarkReadAsync(Guid userId, Guid id, DateTimeOffset at, CancellationToken ct = default)
    {
        var n = Notifications.FirstOrDefault(x => x.Id == id && x.UserId == userId);
        if (n is null) return Task.FromResult(false);
        n.ReadAt ??= at;
        return Task.FromResult(true);
    }

    public Task<int> MarkAllReadAsync(Guid userId, DateTimeOffset at, CancellationToken ct = default)
    {
        var unread = Notifications.Where(n => n.UserId == userId && n.ReadAt is null).ToList();
        foreach (var n in unread) n.ReadAt = at;
        return Task.FromResult(unread.Count);
    }

    public Task UpsertDeviceTokenAsync(Guid userId, string platform, string token, DateTimeOffset at, CancellationToken ct = default)
    {
        var d = Devices.FirstOrDefault(x => x.Token == token);
        if (d is null) Devices.Add(new AxilRep.Domain.Notifications.DeviceToken { UserId = userId, Platform = platform, Token = token });
        else { d.UserId = userId; d.Platform = platform; d.LastSeenAt = at; }
        return Task.CompletedTask;
    }

    public Task<bool> RemoveDeviceTokenAsync(Guid userId, string token, CancellationToken ct = default) =>
        Task.FromResult(Devices.RemoveAll(d => d.UserId == userId && d.Token == token) > 0);

    public Task<IReadOnlyList<AxilRep.Domain.Notifications.DeviceToken>> ListDeviceTokensAsync(Guid userId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<AxilRep.Domain.Notifications.DeviceToken>>(Devices.Where(d => d.UserId == userId).ToList());
}

public sealed class FakePushSender(bool succeed = true, bool throws = false) : AxilRep.Application.Notifications.IPushSender
{
    public string ProviderName => "fake";
    public List<(string Platform, string Token, string Title, string Body)> Sent { get; } = [];

    public Task<AxilRep.Application.Notifications.PushResult> SendAsync(string platform, string token, string title, string body, CancellationToken ct = default)
    {
        if (throws) throw new InvalidOperationException("push boom");
        Sent.Add((platform, token, title, body));
        return Task.FromResult(new AxilRep.Application.Notifications.PushResult(succeed, succeed ? null : "rejected"));
    }
}

public sealed class CapturingSender : ISmsSender
{
    public List<(string Phone, string Body)> Sent { get; } = [];
    public string ProviderName => "test";
    public Task<SmsSendResult> SendAsync(string phone, string body, CancellationToken ct = default)
    {
        Sent.Add((phone, body));
        return Task.FromResult(new SmsSendResult(true, "id", null));
    }
}
