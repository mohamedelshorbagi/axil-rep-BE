namespace AxilRep.Domain.Sms;

/// <summary>One outgoing SMS. Maps to the separate sms_messages table, never to the notification table.</summary>
public sealed class SmsMessage
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string RecipientPhone { get; init; }
    public Guid? UserId { get; init; }
    public Guid? PharmacyId { get; init; }
    public required string EventType { get; init; }
    public required string Body { get; init; }
    public string Language { get; init; } = "en";
    public string? Provider { get; set; }
    public string? ProviderMessageId { get; set; }
    public SmsStatus Status { get; set; } = SmsStatus.Queued;
    public string? Error { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? SentAt { get; set; }
    public DateTimeOffset? DeliveredAt { get; set; }
}
