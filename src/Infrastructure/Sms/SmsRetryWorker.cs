using AxilRep.Application.Sms;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AxilRep.Infrastructure.Sms;

/// <summary>Retries failed SMS messages on a timer (Sms:RetryIntervalSeconds, 0 = off). Every attempt is recorded in sms_messages.</summary>
public sealed class SmsRetryWorker(IServiceScopeFactory scopes, SmsOptions options, ILogger<SmsRetryWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.RetryIntervalSeconds <= 0) return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.RetryIntervalSeconds));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var n = await scope.ServiceProvider.GetRequiredService<SmsService>().RetryDueAsync(ct: stoppingToken);
                if (n > 0) log.LogInformation("Retried {Count} failed SMS messages", n);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "SMS retry run failed");
            }
        }
    }
}
