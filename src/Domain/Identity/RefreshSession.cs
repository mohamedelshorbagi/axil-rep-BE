namespace AxilRep.Domain.Identity;

/// <summary>One refresh token. Maps to refresh_session. Only the SHA-256 hash of the token is stored.</summary>
public sealed class RefreshSession
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid UserId { get; init; }
    public Guid FamilyId { get; init; }
    public required string TokenHash { get; init; }
    public DateTimeOffset IssuedAt { get; init; }
    public DateTimeOffset ExpiresAt { get; init; }
    public DateTimeOffset? RevokedAt { get; set; }
    public Guid? ReplacedBy { get; set; }
    public string? DeviceInfo { get; init; }
}
