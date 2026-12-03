using AxilRep.Domain.Sms;

namespace AxilRep.Application.Sms;

/// <summary>Storage for the separate sms_messages table.</summary>
public interface ISmsMessageStore
{
    Task AddAsync(SmsMessage message, CancellationToken ct = default);
    Task UpdateAsync(SmsMessage message, CancellationToken ct = default);
}
