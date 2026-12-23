using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using System.Security.Claims;
using UnderMineApi.DTOs;
using UnderMineApi.Extensions;
using UnderMineApi.Services;
using UnderMineApi.Services.Security;

namespace UnderMineApi.Controllers;

/// <summary>
/// Admin panel API for clean client archives used by third-party launchers. Access is
/// governed by the configurable <c>clean_builds.issue</c> permission.
/// </summary>
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/admin/clean-builds")]
[Authorize]
[EnableRateLimiting(RateLimitingExtensions.AdminPolicy)]
public class AdminCleanBuildsController : ControllerBase
{
    private readonly CleanBuildArchiveService _archives;
    private readonly AdminAuditService _audit;
    private readonly ILogger<AdminCleanBuildsController> _logger;
    private readonly CleanBuildArchiveQueue? _queue;

    public AdminCleanBuildsController(
        CleanBuildArchiveService archives,
        AdminAuditService audit,
        ILogger<AdminCleanBuildsController> logger,
        CleanBuildArchiveQueue? queue = null)
    {
        _archives = archives;
        _audit = audit;
        _logger = logger;
        _queue = queue;
    }

    private string Actor =>
        LogSanitizer.Clean(User?.Identity?.Name
            ?? User?.FindFirst(ClaimTypes.Name)?.Value
            ?? "system");

    [HttpGet]
    [Authorize(Policy = Permissions.CleanBuildsIssue)]
    public async Task<IActionResult> Get(CancellationToken cancellationToken = default)
    {
        var archives = await _archives.ListActiveAsync(cancellationToken);
        if (_queue != null)
        {
            foreach (var archive in archives)
            {
                if (archive.Status == "ready")
                    continue;
                if (_queue.TryGetStatus(archive.ServerId, out var status) &&
                    status.Status is "queued" or "generating" or "failed")
                {
                    archive.Status = status.Status;
                    if (status.Status == "failed")
                        archive.Error = status.Error;
                }
            }
        }
        return Ok(archives.Select(ToAdminDto));
    }

    /// <summary>
    /// Enables or hides the clean archive of an active server in the bot catalog and public
    /// third-party launcher API. Distribution is enabled per server by default.
    /// </summary>
    [HttpPut("{serverId:long}/distribution")]
    [Authorize(Policy = Permissions.CleanBuildsIssue)]
    public async Task<IActionResult> SetDistribution(
        long serverId,
        [FromBody] CleanBuildDistributionUpdateDto request,
        CancellationToken cancellationToken = default)
    {
        if (request == null)
        {
            return BadRequest(new
            {
                status = StatusCodes.Status400BadRequest,
                error = "INVALID_REQUEST",
                message = "Request body is required."
            });
        }

        var archive = await _archives.SetDistributionEnabledAsync(
            serverId,
            request.Enabled,
            cancellationToken);
        if (archive == null)
        {
            return NotFound(new
            {
                status = StatusCodes.Status404NotFound,
                error = "SERVER_NOT_FOUND",
                message = "Active server not found."
            });
        }

        await _audit.LogAsync(
            Actor,
            "set_clean_archive_distribution",
            "server",
            serverId,
            $"enabled={(request.Enabled ? "true" : "false")}; build={LogSanitizer.Clean(archive.BuildId)}",
            cancellationToken);

        _logger.LogInformation(
            "Admin {Actor} set clean archive distribution for server {ServerId} to {Enabled}.",
            Actor,
            serverId,
            request.Enabled);

        return Ok(ToAdminDto(archive));
    }

    /// <summary>
    /// Replaces the rich-text description shown for this server in the bot download menu.
    /// Null or blank restores the generated default template.
    /// </summary>
    [HttpPut("{serverId:long}/description")]
    [Authorize(Policy = Permissions.CleanBuildsIssue)]
    public async Task<IActionResult> UpdateDescription(
        long serverId,
        [FromBody] CleanBuildDescriptionUpdateDto? request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var archive = await _archives.UpdateDescriptionAsync(
                serverId,
                request?.DescriptionHtml,
                cancellationToken);
            if (archive == null)
            {
                return NotFound(new
                {
                    status = StatusCodes.Status404NotFound,
                    error = "SERVER_NOT_FOUND",
                    message = "Active server not found."
                });
            }

            await _audit.LogAsync(
                Actor,
                "update_clean_archive_description",
                "server",
                serverId,
                $"custom={archive.DescriptionIsCustom.ToString().ToLowerInvariant()}",
                cancellationToken);

            _logger.LogInformation(
                "Admin {Actor} updated clean archive description for server {ServerId} (custom={Custom}).",
                Actor,
                serverId,
                archive.DescriptionIsCustom);

            return Ok(ToAdminDto(archive));
        }
        catch (CleanBuildArchiveException ex)
        {
            return StatusCode(ex.StatusCode, new
            {
                status = ex.StatusCode,
                error = ex.ErrorCode,
                message = ex.Message
            });
        }
    }

    /// <summary>
    /// Builds the current archive for an active server. <c>force=true</c> rebuilds even when
    /// the cached archive for the current build fingerprint already exists.
    /// </summary>
    [HttpPost("{serverId:long}/build")]
    [Authorize(Policy = Permissions.CleanBuildsIssue)]
    public async Task<IActionResult> Build(
        long serverId,
        [FromQuery] bool force = false,
        CancellationToken cancellationToken = default)
    {
        if (_queue != null)
        {
            var queued = _queue.Enqueue(serverId, force, Actor);
            _logger.LogInformation(
                "Admin {Actor} queued clean archive generation for server {ServerId} (force={Force}, alreadyQueued={AlreadyQueued}).",
                Actor,
                serverId,
                force,
                !queued);
            return StatusCode(StatusCodes.Status202Accepted, new CleanBuildArchiveAdminDto
            {
                ServerId = serverId,
                Status = queued ? "queued" : "generating",
                DownloadUrl = BuildAbsoluteDownloadUrl(serverId),
                Error = queued ? null : "Archive generation is already queued or running."
            });
        }

        try
        {
            var archive = await _archives.GenerateAsync(serverId, force, cancellationToken);
            await _audit.LogAsync(
                Actor,
                "build_clean_archive",
                "server",
                serverId,
                $"build={LogSanitizer.Clean(archive.BuildId)}; files={archive.FileCount}; bytes={archive.SizeBytes}; force={force}",
                cancellationToken);

            _logger.LogInformation(
                "Admin {Actor} prepared clean archive for server {ServerId} (build {BuildId}, force={Force}).",
                Actor,
                serverId,
                LogSanitizer.Clean(archive.BuildId),
                force);

            return Ok(ToAdminDto(archive));
        }
        catch (CleanBuildArchiveException ex)
        {
            _logger.LogWarning(
                ex,
                "Admin {Actor} failed to build clean archive for server {ServerId} (status={Status}, code={ErrorCode}, force={Force}).",
                Actor,
                serverId,
                ex.StatusCode,
                ex.ErrorCode,
                force);
            return StatusCode(ex.StatusCode, new
            {
                status = ex.StatusCode,
                error = ex.ErrorCode,
                message = ex.Message
            });
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogWarning(
                ex,
                "Clean archive build request for server {ServerId} was cancelled (actor={Actor}, force={Force}).",
                serverId,
                Actor,
                force);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Unexpected error building clean archive for server {ServerId} (actor={Actor}, force={Force}).",
                serverId,
                Actor,
                force);
            return StatusCode(StatusCodes.Status500InternalServerError, new
            {
                status = StatusCodes.Status500InternalServerError,
                error = "CLEAN_ARCHIVE_FAILED",
                message = "Could not prepare the clean archive."
            });
        }
    }

    private CleanBuildArchiveAdminDto ToAdminDto(CleanBuildArchiveAdminDto archive)
    {
        if (archive.DownloadUrl != null)
            archive.DownloadUrl = BuildAbsoluteDownloadUrl(archive.ServerId);
        return archive;
    }

    private string BuildAbsoluteDownloadUrl(long serverId)
    {
        var path = CleanBuildArchiveService.GetPublicDownloadPath(serverId);
        if (Request?.Scheme is "http" or "https" && Request.Host.HasValue)
            return $"{Request.Scheme}://{Request.Host}{Request.PathBase}{path}";

        return path;
    }
}
