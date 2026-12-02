using AxilRep.Application.Sms;
using Microsoft.Extensions.Logging;

namespace AxilRep.Infrastructure.Sms;

/// <summary>Default provider until a real one is chosen: logs the message and reports success.</summary>
public sealed class LogOnlySmsSender(ILogger<LogOnlySmsSender> logger) : ISmsSender
{
    public string ProviderName => "log";

    public Task<SmsSendResult> SendAsync(string phone, string body, CancellationToken ct = default)
    {
        logger.LogInformation("SMS (log-only) to {Phone}: {Body}", phone, body);
        return Task.FromResult(new SmsSendResult(true, Guid.NewGuid().ToString("N"), null));
    }
}
