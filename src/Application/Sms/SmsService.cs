using AxilRep.Domain.Sms;

namespace AxilRep.Application.Sms;

/// <summary>Separate SMS service: writes every message to sms_messages and sends it through the configured provider.</summary>
public sealed class SmsService(ISmsSender sender, ISmsMessageStore store, SmsOptions options, TimeProvider clock)
{
    public async Task<SmsMessage> SendAsync(SmsMessage message, CancellationToken ct = default)
    {
        message.Provider = sender.ProviderName;
        await store.AddAsync(message, ct);
        return await AttemptAsync(message, ct);
    }

    /// <summary>Manual resend of one failed message from the SMS report. Ignores the automatic attempt limit.</summary>
    public async Task<SmsMessage?> ResendAsync(Guid id, CancellationToken ct = default)
    {
        var message = await store.GetAsync(id, ct);
        if (message is null || message.Status != SmsStatus.Failed) return null;
        message.Provider = sender.ProviderName;
        return await AttemptAsync(message, ct);
    }

    /// <summary>Retries failed messages that still have attempts left. Returns how many were attempted.</summary>
    public async Task<int> RetryDueAsync(int batch = 50, CancellationToken ct = default)
    {
        var due = await store.ListRetryableAsync(options.MaxAttempts, batch, ct);
        foreach (var message in due)
        {
            message.Provider = sender.ProviderName;
            await AttemptAsync(message, ct);
        }
        return due.Count;
    }

    public bool CanRetry(SmsMessage message) =>
        message.Status == SmsStatus.Failed && message.Attempts < options.MaxAttempts;

    private async Task<SmsMessage> AttemptAsync(SmsMessage message, CancellationToken ct)
    {
        message.Attempts++;
        SmsSendResult result;
        try
        {
            result = await sender.SendAsync(message.RecipientPhone, message.Body, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result = new SmsSendResult(false, null, ex.Message);
        }

        if (result.Success)
        {
            message.Status = SmsStatus.Sent;
            message.ProviderMessageId = result.ProviderMessageId;
            message.SentAt = clock.GetUtcNow();
            message.Error = null;
        }
        else
        {
            message.Status = SmsStatus.Failed;
            message.Error = string.IsNullOrWhiteSpace(result.Error) ? "Unknown provider error" : result.Error;
        }

        await store.UpdateAsync(message, ct);
        return message;
    }
}
