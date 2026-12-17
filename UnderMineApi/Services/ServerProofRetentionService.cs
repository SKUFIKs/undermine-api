using Microsoft.EntityFrameworkCore;
using UnderMineApi.Data;

namespace UnderMineApi.Services;

/// <summary>
/// Removes expired server proof rows after ServerAuth:ProofRetentionHours. Keeping them
/// beyond the proof lifetime preserves replay protection for old tokens during a grace
/// window while preventing unbounded table growth.
/// </summary>
public sealed class ServerProofRetentionService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<ServerProofRetentionService> _logger;
    private readonly int _retentionHours;
    private readonly TimeSpan _interval;

    public ServerProofRetentionService(
        IServiceScopeFactory scopeFactory,
        IConfiguration configuration,
        ILogger<ServerProofRetentionService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _retentionHours = Math.Clamp(
            configuration.GetValue("ServerAuth:ProofRetentionHours", 24), 1, 720);
        var minutes = Math.Clamp(
            configuration.GetValue("ServerAuth:CleanupIntervalMinutes", 60), 1, 1440);
        _interval = TimeSpan.FromMinutes(minutes);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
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
                _logger.LogWarning(ex, "Server proof retention cleanup failed.");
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
        var cutoff = DateTimeOffset.UtcNow.AddHours(-_retentionHours).ToUnixTimeSeconds();
        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var deleted = await context.ServerProofs
            .Where(p => p.ExpiresAt < cutoff)
            .ExecuteDeleteAsync(cancellationToken);

        if (deleted > 0)
        {
            _logger.LogInformation(
                "Deleted {Count} expired server proof rows older than {Hours} hours.",
                deleted,
                _retentionHours);
        }
    }
}
