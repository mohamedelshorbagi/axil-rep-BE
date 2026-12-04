using AxilRep.Application.Notifications;
using Microsoft.Extensions.Logging;

namespace AxilRep.Infrastructure.Notifications;

/// <summary>Default push provider: logs and reports success. The FCM adapter replaces it by configuration.</summary>
public sealed class LogOnlyPushSender(ILogger<LogOnlyPushSender> log) : IPushSender
{
    public string ProviderName => "log";

    public Task<PushResult> SendAsync(string platform, string token, string title, string body, CancellationToken ct = default)
    {
        log.LogInformation("Push (log only) to {Platform} device: {Title}", platform, title);
        return Task.FromResult(new PushResult(true, null));
    }
}
