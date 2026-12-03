using AxilRep.Domain.Sms;

namespace AxilRep.Application.Sms;

/// <summary>Separate SMS service: writes every message to sms_messages and sends it through the configured provider.</summary>
public sealed class SmsService(ISmsSender sender, ISmsMessageStore store, SmsOptions options)
{
    public async Task<SmsMessage> SendAsync(SmsMessage message, CancellationToken ct = default)
    {
        message.Provider = sender.ProviderName;
        await store.AddAsync(message, ct);

        message.Attempts++;
        var result = await sender.SendAsync(message.RecipientPhone, message.Body, ct);
        if (result.Success)
        {
            message.Status = SmsStatus.Sent;
            message.ProviderMessageId = result.ProviderMessageId;
            message.SentAt = DateTimeOffset.UtcNow;
            message.Error = null;
        }
        else
        {
            message.Status = SmsStatus.Failed;
            message.Error = result.Error;
        }

        await store.UpdateAsync(message, ct);
        return message;
    }

    public bool CanRetry(SmsMessage message) =>
        message.Status == SmsStatus.Failed && message.Attempts < options.MaxAttempts;
}
