using AxilRep.Domain.Notifications;

namespace AxilRep.Application.Notifications;

public interface INotificationStore
{
    Task AddAsync(Notification notification, CancellationToken ct = default);
    Task<IReadOnlyList<Notification>> ListForUserAsync(Guid userId, bool unreadOnly, int take, CancellationToken ct = default);
    Task<int> CountUnreadAsync(Guid userId, CancellationToken ct = default);
    /// <summary>Marks one of the user's own notifications as read. False when it is not theirs or does not exist.</summary>
    Task<bool> MarkReadAsync(Guid userId, Guid id, DateTimeOffset at, CancellationToken ct = default);
    Task<int> MarkAllReadAsync(Guid userId, DateTimeOffset at, CancellationToken ct = default);
    /// <summary>Registers a push token; a token that already exists moves to this user.</summary>
    Task UpsertDeviceTokenAsync(Guid userId, string platform, string token, DateTimeOffset at, CancellationToken ct = default);
    Task<bool> RemoveDeviceTokenAsync(Guid userId, string token, CancellationToken ct = default);
    Task<IReadOnlyList<DeviceToken>> ListDeviceTokensAsync(Guid userId, CancellationToken ct = default);
}

/// <param name="TokenInvalid">The provider says the token is no longer valid (app uninstalled); the token is removed.</param>
public sealed record PushResult(bool Success, string? Error, bool TokenInvalid = false);

/// <summary>Push provider adapter (FCM). Provider is chosen in configuration (Push:Provider); default is a log-only stub.</summary>
public interface IPushSender
{
    string ProviderName { get; }
    Task<PushResult> SendAsync(string platform, string token, string title, string body, CancellationToken ct = default);
}
