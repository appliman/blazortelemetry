using BlazorTelemetry.Core;

namespace BlazorTelemetry.AspNetCore;

internal sealed class TelemetryRetentionService(
    IServiceScopeFactory scopeFactory,
    BlazorTelemetryOptions options,
    CollectorCounters counters,
    ILogger<TelemetryRetentionService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(15));
        do
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var repository = scope.ServiceProvider.GetRequiredService<IMediator>();
                var now = DateTimeOffset.UtcNow;
                var rawDays = Math.Clamp(options.RawRetentionDays, 1, BlazorTelemetryOptions.MAX_RETENTION_DAYS);
                var metricDays = Math.Clamp(options.MetricRetentionDays, 1, BlazorTelemetryOptions.MAX_RETENTION_DAYS);
                var purged = await repository.Purge(now.AddDays(-rawDays), now.AddDays(-metricDays), options.MaximumDatabaseBytes, stoppingToken);
                counters.AddPurged(purged);
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Telemetry cleanup failed.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
