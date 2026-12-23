namespace UnderMineApi.Services;

/// <summary>
/// Drains clean archive generation jobs one server at a time. Archive creation reads and
/// compresses thousands of files and may take several minutes; keeping it out of the HTTP
/// request prevents reverse-proxy timeouts from cancelling the upload.
/// </summary>
public sealed class CleanBuildArchiveWorkerService : BackgroundService
{
    private readonly CleanBuildArchiveQueue _queue;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<CleanBuildArchiveWorkerService> _logger;

    public CleanBuildArchiveWorkerService(
        CleanBuildArchiveQueue queue,
        IServiceScopeFactory scopeFactory,
        ILogger<CleanBuildArchiveWorkerService> logger)
    {
        _queue = queue;
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var job in _queue.ReadAllAsync(stoppingToken))
            {
                _queue.MarkGenerating(job.ServerId);
                _logger.LogInformation(
                    "Clean archive worker started server {ServerId} (force={Force}, actor={Actor}).",
                    job.ServerId,
                    job.Force,
                    LogSanitizer.Clean(job.Actor));

                try
                {
                    using var scope = _scopeFactory.CreateScope();
                    var archives = scope.ServiceProvider.GetRequiredService<CleanBuildArchiveService>();
                    var archive = await archives.GenerateAsync(job.ServerId, job.Force, stoppingToken);

                    try
                    {
                        var audit = scope.ServiceProvider.GetRequiredService<AdminAuditService>();
                        await audit.LogAsync(
                            job.Actor,
                            "build_clean_archive",
                            "server",
                            job.ServerId,
                            $"build={LogSanitizer.Clean(archive.BuildId)}; files={archive.FileCount}; bytes={archive.SizeBytes}; force={job.Force}",
                            stoppingToken);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(
                            ex,
                            "Clean archive was generated for server {ServerId}, but the audit entry could not be written.",
                            job.ServerId);
                    }

                    _queue.MarkReady(job.ServerId);
                    _logger.LogInformation(
                        "Clean archive worker finished server {ServerId}: {FileName} ({Bytes} bytes, {Files} files).",
                        job.ServerId,
                        archive.FileName,
                        archive.SizeBytes,
                        archive.FileCount);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    _queue.MarkFailed(
                        job.ServerId,
                        "CLEAN_ARCHIVE_CANCELLED",
                        "Archive generation was interrupted by a server restart. Try again.");
                    _logger.LogWarning(
                        "Clean archive worker stopped while generating server {ServerId}.",
                        job.ServerId);
                    break;
                }
                catch (CleanBuildArchiveException ex)
                {
                    _queue.MarkFailed(job.ServerId, ex.ErrorCode, ex.Message);
                    _logger.LogWarning(
                        ex,
                        "Clean archive generation failed for server {ServerId} (status={Status}, code={ErrorCode}).",
                        job.ServerId,
                        ex.StatusCode,
                        ex.ErrorCode);
                }
                catch (Exception ex)
                {
                    _queue.MarkFailed(job.ServerId, "CLEAN_ARCHIVE_FAILED", "Could not prepare the clean archive.");
                    _logger.LogError(
                        ex,
                        "Unexpected clean archive generation failure for server {ServerId}.",
                        job.ServerId);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }
}
