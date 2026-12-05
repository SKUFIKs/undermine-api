using Microsoft.EntityFrameworkCore;
using UnderMineApi.Data;

namespace UnderMineApi.Services;

/// <summary>
/// Deletes chat messages older than <c>ServerChat:RetentionDays</c>. Runs once at startup
/// and then every <c>ServerChat:RetentionIntervalHours</c> hours. Zero disables retention.
/// </summary>
public sealed class ServerChatRetentionService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<ServerChatRetentionService> _logger;
    private readonly int _retentionDays;
    private readonly TimeSpan _interval;

    public ServerChatRetentionService(
        IServiceScopeFactory scopeFactory,
        IConfiguration configuration,
        ILogger<ServerChatRetentionService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _retentionDays = Math.Clamp(
            configuration.GetValue("ServerChat:RetentionDays", 30), 0, 365);
        var intervalHours = Math.Clamp(
            configuration.GetValue("ServerChat:RetentionIntervalHours", 24), 1, 168);
        _interval = TimeSpan.FromHours(intervalHours);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_retentionDays <= 0)
        {
            _logger.LogInformation(
                "Server chat retention is disabled (ServerChat:RetentionDays=0).");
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
                _logger.LogWarning(ex, "Server chat retention cleanup failed.");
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
        var cutoff = DateTimeOffset.UtcNow.AddDays(-_retentionDays).ToUnixTimeMilliseconds();
        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var deleted = await context.ServerChatMessages
            .Where(m => m.SentAt < cutoff)
            .ExecuteDeleteAsync(cancellationToken);

        if (deleted > 0)
        {
            _logger.LogInformation(
                "Deleted {Count} server chat messages older than {Days} days.",
                deleted, _retentionDays);
        }
    }
}
