namespace AxilRep.Domain.Identity;

public static class PasswordPurpose
{
    public const string SetPassword = "set_password";
    public const string ResetPassword = "reset_password";
}

/// <summary>Single-use link token for setting or resetting a password. Maps to password_token.</summary>
public sealed class PasswordToken
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid UserId { get; init; }
    public required string Purpose { get; init; }
    public required string TokenHash { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset ExpiresAt { get; init; }
    public DateTimeOffset? UsedAt { get; set; }
}
