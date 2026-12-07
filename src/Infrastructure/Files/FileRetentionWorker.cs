using AxilRep.Application.Files;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AxilRep.Infrastructure.Files;

/// <summary>Removes stored objects past their retention period (Files:RetentionIntervalMinutes, 0 = off). The stored_file row stays as the record.</summary>
public sealed class FileRetentionWorker(IServiceScopeFactory scopes, FileStorageOptions options, ILogger<FileRetentionWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.RetentionIntervalMinutes <= 0) return;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(options.RetentionIntervalMinutes));
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var n = await scope.ServiceProvider.GetRequiredService<FileService>().PurgeExpiredAsync(stoppingToken);
                if (n > 0) log.LogInformation("Removed {Count} files past their retention period", n);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "File retention run failed");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
