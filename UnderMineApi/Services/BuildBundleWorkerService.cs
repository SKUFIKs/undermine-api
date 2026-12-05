namespace UnderMineApi.Services;

/// <summary>
/// Drains the repack queue one build at a time. Single-threaded on purpose: packing reads
/// thousands of small files and the API may be running on a small VPS.
/// </summary>
public sealed class BuildBundleWorkerService : BackgroundService
{
    private readonly BuildBundleQueue _queue;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<BuildBundleWorkerService> _logger;

    public BuildBundleWorkerService(
        BuildBundleQueue queue,
        IServiceScopeFactory scopeFactory,
        ILogger<BuildBundleWorkerService> logger)
    {
        _queue = queue;
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var buildInstanceId in _queue.ReadAllAsync(stoppingToken))
            {
                try
                {
                    using var scope = _scopeFactory.CreateScope();
                    var bundles = scope.ServiceProvider.GetRequiredService<BuildBundleService>();
                    var result = await bundles.RepackBuildAsync(buildInstanceId, stoppingToken);

                    if (result == null)
                    {
                        _logger.LogInformation(
                            "Build {BuildId} was not repacked (missing, not completed, or invalid manifest).",
                            buildInstanceId);
                    }
                    else
                    {
                        _logger.LogInformation(
                            "Repack finished for build {BuildId}: {Bundles} bundles, {Files} files.",
                            buildInstanceId, result.Bundles, result.BundledFiles);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Build bundle repack failed for build {BuildId}", buildInstanceId);
                }
                finally
                {
                    _queue.MarkCompleted(buildInstanceId);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }
}
