using AxilRep.Domain.Sms;

namespace AxilRep.Application.Sms;

/// <summary>Storage for the separate sms_messages table.</summary>
public interface ISmsMessageStore
{
    Task AddAsync(SmsMessage message, CancellationToken ct = default);
    Task UpdateAsync(SmsMessage message, CancellationToken ct = default);
    Task<SmsMessage?> GetAsync(Guid id, CancellationToken ct = default);
    Task<SmsPage> ListAsync(SmsQuery query, CancellationToken ct = default);
    /// <summary>Failed messages that still have attempts left, oldest first.</summary>
    Task<IReadOnlyList<SmsMessage>> ListRetryableAsync(int maxAttempts, int take, CancellationToken ct = default);
    /// <summary>Counts per event type and status inside the date range (the SMS report).</summary>
    Task<IReadOnlyList<SmsCount>> CountAsync(DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct = default);
}
