using Microsoft.EntityFrameworkCore;
using UnderMineApi.Data;

namespace UnderMineApi.Services;

/// <summary>
/// Deletes player statistics rows whose server-side receipt time is older than
/// <c>PlayerStats:RetentionDays</c>. Zero keeps rows until the server is deleted (the FK
/// cascade removes them together with <c>server_manifests</c>). Runs once at startup and
/// then every <c>PlayerStats:RetentionIntervalHours</c> hours.
/// </summary>
public sealed class PlayerStatsRetentionService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<PlayerStatsRetentionService> _logger;
    private readonly int _retentionDays;
    private readonly TimeSpan _interval;

    public PlayerStatsRetentionService(
        IServiceScopeFactory scopeFactory,
        IConfiguration configuration,
        ILogger<PlayerStatsRetentionService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _retentionDays = Math.Clamp(
            configuration.GetValue("PlayerStats:RetentionDays", 0), 0, 3650);
        var intervalHours = Math.Clamp(
            configuration.GetValue("PlayerStats:RetentionIntervalHours", 24), 1, 168);
        _interval = TimeSpan.FromHours(intervalHours);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_retentionDays <= 0)
        {
            _logger.LogInformation(
                "Player stats retention is disabled (PlayerStats:RetentionDays=0).");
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
                _logger.LogWarning(ex, "Player stats retention cleanup failed.");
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

    internal async Task<int> CleanupAsync(CancellationToken cancellationToken)
    {
        var cutoff = DateTimeOffset.UtcNow.AddDays(-_retentionDays).ToUnixTimeMilliseconds();
        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var deleted = await context.ServerPlayerStats
            .Where(s => s.ReceivedAt < cutoff)
            .ExecuteDeleteAsync(cancellationToken);

        if (deleted > 0)
        {
            _logger.LogInformation(
                "Deleted {Count} player statistics rows older than {Days} days.",
                deleted, _retentionDays);
        }

        return deleted;
    }
}
