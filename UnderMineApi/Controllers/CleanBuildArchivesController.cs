using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using UnderMineApi.DTOs;
using UnderMineApi.Extensions;
using UnderMineApi.Models;
using UnderMineApi.Services;
using UnderMineApi.Services.Interfaces;

namespace UnderMineApi.Controllers;

/// <summary>
/// Public endpoints used by third-party launchers to discover and download clean client
/// archives for active servers. The stable download URL always resolves the server's
/// currently linked build and redirects to its immutable CDN archive.
/// </summary>
[ApiController]
[Route("api/v1.0")]
[EnableRateLimiting(RateLimitingExtensions.ApiPolicy)]
public class CleanBuildArchivesController : ControllerBase
{
    private readonly CleanBuildArchiveService _archives;
    private readonly IAccessGateService? _accessGate;

    public CleanBuildArchivesController(
        CleanBuildArchiveService archives,
        IAccessGateService? accessGate = null)
    {
        _archives = archives;
        _accessGate = accessGate;
    }

    [HttpGet("servers/clean-archives")]
    [HttpHead("servers/clean-archives")]
    [AllowAnonymous]
    public async Task<IActionResult> List(CancellationToken cancellationToken = default)
    {
        var blocked = await CheckAccessGateAsync(cancellationToken);
        if (blocked != null)
            return blocked;

        var archives = await _archives.ListActiveAsync(cancellationToken);
        Response.Headers.CacheControl = "no-store";
        return Ok(archives
            .Where(archive => archive.DistributionEnabled)
            .Select(ToPublicDto));
    }

    [HttpGet("servers/{id:long}/clean-archive")]
    [HttpHead("servers/{id:long}/clean-archive")]
    [AllowAnonymous]
    public async Task<IActionResult> Get(long id, CancellationToken cancellationToken = default)
    {
        var blocked = await CheckAccessGateAsync(cancellationToken);
        if (blocked != null)
            return blocked;

        var archive = await _archives.GetActiveAsync(id, cancellationToken);
        if (archive == null)
            return NotFound(new { Error = "SERVER_NOT_FOUND" });
        if (!archive.DistributionEnabled)
        {
            Response.Headers.CacheControl = "no-store";
            return NotFound(new { Error = "CLEAN_ARCHIVE_DISABLED" });
        }

        Response.Headers.CacheControl = "no-store";
        return Ok(ToPublicDto(archive));
    }

    /// <summary>
    /// Returns the current clean archive for an active server. The first request after a
    /// build change generates and caches the ZIP; subsequent requests redirect straight to
    /// the CDN object.
    /// </summary>
    [HttpGet("servers/{id:long}/clean-archive/download")]
    [HttpHead("servers/{id:long}/clean-archive/download")]
    [AllowAnonymous]
    public async Task<IActionResult> Download(long id, CancellationToken cancellationToken = default)
    {
        var blocked = await CheckAccessGateAsync(cancellationToken);
        if (blocked != null)
            return blocked;

        try
        {
            var download = await _archives.PrepareDownloadAsync(id, cancellationToken);
            Response.Headers.CacheControl = "no-store";
            return Redirect(download.DirectUrl);
        }
        catch (CleanBuildArchiveException ex)
        {
            Response.Headers.CacheControl = "no-store";
            return StatusCode(ex.StatusCode, new
            {
                status = ex.StatusCode,
                error = ex.ErrorCode,
                message = ex.Message
            });
        }
    }

    private CleanBuildArchiveDto ToPublicDto(CleanBuildArchiveAdminDto archive) => new()
    {
        ServerId = archive.ServerId,
        ServerName = archive.ServerName,
        GameVersion = archive.GameVersion,
        LoaderType = archive.LoaderType,
        LoaderVersion = archive.LoaderVersion,
        BuildId = archive.BuildId,
        BuildName = archive.BuildName,
        Status = archive.Status,
        FileName = archive.FileName,
        SizeBytes = archive.SizeBytes,
        Sha256 = archive.Sha256,
        FileCount = archive.FileCount,
        DescriptionHtml = archive.DescriptionHtml,
        DownloadUrl = archive.DownloadUrl == null
            ? null
            : BuildAbsoluteDownloadUrl(archive.ServerId)
    };

    private string BuildAbsoluteDownloadUrl(long serverId)
    {
        var path = CleanBuildArchiveService.GetPublicDownloadPath(serverId);
        if (Request?.Scheme is "http" or "https" && Request.Host.HasValue)
            return $"{Request.Scheme}://{Request.Host}{Request.PathBase}{path}";

        return path;
    }

    private async Task<IActionResult?> CheckAccessGateAsync(CancellationToken cancellationToken)
    {
        if (_accessGate == null || !_accessGate.IsEnabled)
            return null;

        long? userId = null;
        if (User?.Identity?.IsAuthenticated == true)
        {
            var raw = User.FindFirst("UserId")?.Value
                      ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (long.TryParse(raw, out var parsed) && parsed > 0)
                userId = parsed;
        }

        var result = await _accessGate.CheckAsync(
            userId,
            null,
            UserPermissions.DownloadBuilds,
            cancellationToken);
        if (result.Allowed)
            return null;

        Response.Headers.CacheControl = "no-store";
        return StatusCode(StatusCodes.Status403Forbidden, new
        {
            status = StatusCodes.Status403Forbidden,
            error = result.ErrorCode ?? "ACCESS_GATE_REQUIRED",
            message = result.Message ?? _accessGate.Message,
            reason = result.BanReason,
            expires_at = result.BanExpiresAt
        });
    }
}
