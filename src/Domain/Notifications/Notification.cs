namespace AxilRep.Domain.Notifications;

/// <summary>One in-app inbox entry. Maps to the notification table (SMS is never stored here).</summary>
public sealed class Notification
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid UserId { get; init; }
    public required string EventType { get; init; }
    public required string TitleEn { get; init; }
    public required string TitleAr { get; init; }
    public required string BodyEn { get; init; }
    public required string BodyAr { get; init; }
    public string? RefType { get; init; }
    public Guid? RefId { get; init; }
    public DateTimeOffset? ReadAt { get; set; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>A push token (FCM) registered by a user's device or browser.</summary>
public sealed class DeviceToken
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public required string Platform { get; set; }
    public required string Token { get; init; }
    public DateTimeOffset LastSeenAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
}
