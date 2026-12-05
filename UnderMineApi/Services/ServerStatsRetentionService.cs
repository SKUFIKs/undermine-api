using Microsoft.EntityFrameworkCore;
using UnderMineApi.Data;

namespace UnderMineApi.Services;

/// <summary>
/// Deletes raw server metric samples older than <c>ServerStats:RetentionDays</c> so the
/// database does not grow forever. Runs once at startup and then every
/// <c>ServerStats:RetentionIntervalHours</c> hours.
/// </summary>
public sealed class ServerStatsRetentionService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<ServerStatsRetentionService> _logger;
    private readonly int _retentionDays;
    private readonly TimeSpan _interval;

    public ServerStatsRetentionService(
        IServiceScopeFactory scopeFactory,
        IConfiguration configuration,
        ILogger<ServerStatsRetentionService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _retentionDays = Math.Clamp(
            configuration.GetValue("ServerStats:RetentionDays", 14), 0, 365);
        var intervalHours = Math.Clamp(
            configuration.GetValue("ServerStats:RetentionIntervalHours", 24), 1, 168);
        _interval = TimeSpan.FromHours(intervalHours);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_retentionDays <= 0)
        {
            _logger.LogInformation(
                "Server metric sample retention is disabled (ServerStats:RetentionDays=0).");
            return;
        }

        using var timer = new PeriodicTimer(_interval);

        do
        {
            try
            {
                await CleanupAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Server metric sample retention cleanup failed.");
            }
        }
        while (await WaitForNextTickAsync(timer, stoppingToken));
    }

    private static async Task<bool> WaitForNextTickAsync(
        PeriodicTimer timer,
        CancellationToken cancellationToken)
    {
        try
        {
            return await timer.WaitForNextTickAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private async Task CleanupAsync(CancellationToken cancellationToken)
    {
        var cutoff = DateTimeOffset.UtcNow.AddDays(-_retentionDays).ToUnixTimeSeconds();
        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var deleted = await context.ServerMetricSamples
            .Where(s => s.RecordedAt < cutoff)
            .ExecuteDeleteAsync(cancellationToken);

        if (deleted > 0)
        {
            _logger.LogInformation(
                "Deleted {Count} server metric samples older than {Days} days.",
                deleted, _retentionDays);
        }
    }
}
