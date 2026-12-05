using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace UnderMineApi.Services;

/// <summary>
/// Periodically pings configured Minecraft servers, scrapes optional Prometheus exporter
/// metrics and updates <c>server_statuses</c> plus <c>server_metric_samples</c>. Only one API
/// node should run the monitor; <c>ServerPing:WorkerEnabled</c> defaults to
/// <c>Build:WorkerEnabled</c> so standby/DR replicas stay quiet.
/// </summary>
public sealed class ServerStatusMonitorService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IConfiguration _configuration;
    private readonly ILogger<ServerStatusMonitorService> _logger;

    public ServerStatusMonitorService(
        IServiceScopeFactory scopeFactory,
        IConfiguration configuration,
        ILogger<ServerStatusMonitorService> logger)
    {
        _scopeFactory = scopeFactory;
        _configuration = configuration;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_configuration.GetValue("ServerPing:Enabled", true))
        {
            _logger.LogInformation("Server status monitor is disabled (ServerPing:Enabled=false).");
            return;
        }

        var workerEnabled = _configuration.GetValue(
            "ServerPing:WorkerEnabled",
            _configuration.GetValue("Build:WorkerEnabled", true));

        if (!workerEnabled)
        {
            _logger.LogInformation(
                "Server status monitor is disabled on this replica (ServerPing:WorkerEnabled=false).");
            return;
        }

        var intervalSeconds = Math.Clamp(
            _configuration.GetValue("ServerPing:IntervalSeconds", 30), 10, 3600);
        var interval = TimeSpan.FromSeconds(intervalSeconds);

        _logger.LogInformation("Server status monitor started; interval {Interval}s", intervalSeconds);

        // Let migrations/startup complete and avoid a thundering herd during a rolling deploy.
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var statusService = scope.ServiceProvider.GetRequiredService<ServerStatusService>();
                var result = await statusService.PingAllAsync(stoppingToken);

                _logger.LogDebug(
                    "Server ping cycle: {Online}/{Total} online, {Failed} offline",
                    result.Online, result.Total, result.Failed);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // A transient DB/network issue must not kill the background service.
                _logger.LogWarning(ex, "Server status ping cycle failed");
            }

            try
            {
                await Task.Delay(interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
