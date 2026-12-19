using UnderMineApi.Options;

namespace UnderMineApi.Services;

/// <summary>
/// Minute scheduler for announcements whose campaign start time has arrived. Standby
/// replicas and installations with Telegram notifications disabled skip the tick.
/// </summary>
public sealed class ApplicationAnnouncementSchedulerService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IConfiguration _configuration;
    private readonly ILogger<ApplicationAnnouncementSchedulerService> _logger;

    public ApplicationAnnouncementSchedulerService(
        IServiceScopeFactory scopeFactory,
        IConfiguration configuration,
        ILogger<ApplicationAnnouncementSchedulerService> logger)
    {
        _scopeFactory = scopeFactory;
        _configuration = configuration;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (ShouldProcessTick(_configuration))
                {
                    using var scope = _scopeFactory.CreateScope();
                    var announcements = scope.ServiceProvider
                        .GetRequiredService<ApplicationAnnouncementService>();
                    await announcements.ProcessDueAnnouncementsAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Application announcement scheduler tick failed.");
            }

            try
            {
                await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    internal static bool ShouldProcessTick(IConfiguration configuration) =>
        configuration.GetValue("TelegramBot:Enabled", false) &&
        configuration.GetValue("TelegramBot:NotificationsEnabled", true) &&
        RuntimeFlags.RunBuildWorker(configuration);
}
