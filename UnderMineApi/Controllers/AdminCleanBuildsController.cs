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

    public AdminCleanBuildsController(
        CleanBuildArchiveService archives,
        AdminAuditService audit,
        ILogger<AdminCleanBuildsController> logger)
    {
        _archives = archives;
        _audit = audit;
        _logger = logger;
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
        return Ok(archives.Select(ToAdminDto));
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
            return StatusCode(ex.StatusCode, new
            {
                status = ex.StatusCode,
                error = ex.ErrorCode,
                message = ex.Message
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
