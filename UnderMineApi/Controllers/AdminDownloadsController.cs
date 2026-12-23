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
/// Admin panel API for the client download catalog: global availability switch,
/// artifact CRUD, S3 uploads and GitHub Releases synchronization.
/// </summary>
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/admin/downloads")]
[Authorize]
[EnableRateLimiting(RateLimitingExtensions.AdminPolicy)]
public class AdminDownloadsController : ControllerBase
{
    private readonly ClientDownloadService _downloads;
    private readonly ILogger<AdminDownloadsController> _logger;

    public AdminDownloadsController(
        ClientDownloadService downloads,
        ILogger<AdminDownloadsController> logger)
    {
        _downloads = downloads;
        _logger = logger;
    }

    private string Actor =>
        LogSanitizer.Clean(User?.Identity?.Name
            ?? User?.FindFirst(ClaimTypes.Name)?.Value
            ?? "system");

    [HttpGet]
    [Authorize(Policy = Permissions.BuildsUpload)]
    public async Task<IActionResult> Get(CancellationToken cancellationToken = default)
    {
        return Ok(await _downloads.GetAdminCatalogAsync(cancellationToken));
    }

    [HttpPut("settings")]
    [Authorize(Policy = Permissions.SettingsManagePolicy)]
    public async Task<IActionResult> UpdateSettings(
        [FromBody] ClientDownloadsSettingsUpdateDto request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var settings = await _downloads.UpdateSettingsAsync(
                request.Enabled,
                request.DisabledMessage ?? string.Empty,
                Actor,
                viaTelegram: false,
                cleanBuildDownloadsEnabled: request.CleanBuildDownloadsEnabled,
                ct: cancellationToken);

            _logger.LogInformation(
                "Admin {Actor} updated client download settings (enabled={Enabled}).",
                Actor,
                settings.Enabled);

            return Ok(settings);
        }
        catch (ClientDownloadException ex)
        {
            return ToError(ex);
        }
    }

    [HttpPut("artifacts")]
    [Authorize(Policy = Permissions.BuildsUpload)]
    public async Task<IActionResult> UpsertArtifact(
        [FromBody] ClientDownloadArtifactUpsertDto request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var artifact = await _downloads.UpsertArtifactAsync(request, Actor, cancellationToken);
            _logger.LogInformation(
                "Admin {Actor} saved download artifact {ArtifactId}.",
                Actor,
                artifact.Id);
            return Ok(artifact);
        }
        catch (ClientDownloadException ex)
        {
            return ToError(ex);
        }
    }

    [HttpPost("artifacts/{id:int}/upload")]
    [Authorize(Policy = Permissions.BuildsUpload)]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(ClientDownloadService.MaxUploadBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = ClientDownloadService.MaxUploadBytes)]
    public async Task<IActionResult> UploadArtifact(
        int id,
        [FromForm] IFormFile file,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var artifact = await _downloads.UploadArtifactAsync(id, file, Actor, cancellationToken);
            _logger.LogInformation(
                "Admin {Actor} uploaded file for download artifact {ArtifactId}.",
                Actor,
                artifact.Id);
            return Ok(artifact);
        }
        catch (ClientDownloadException ex)
        {
            return ToError(ex);
        }
    }

    [HttpDelete("artifacts/{id:int}")]
    [Authorize(Policy = Permissions.BuildsUpload)]
    public async Task<IActionResult> DeleteArtifact(
        int id,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await _downloads.DeleteArtifactAsync(id, Actor, cancellationToken);
            _logger.LogInformation("Admin {Actor} deleted download artifact {ArtifactId}.", Actor, id);
            return NoContent();
        }
        catch (ClientDownloadException ex)
        {
            return ToError(ex);
        }
    }

    [HttpPost("sync-github")]
    [Authorize(Policy = Permissions.BuildsUpload)]
    public async Task<IActionResult> SyncGitHub(
        [FromQuery] bool includePrerelease = false,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await _downloads.SyncFromGitHubAsync(
                includePrerelease,
                Actor,
                cancellationToken);

            _logger.LogInformation(
                "Admin {Actor} synchronized launcher release {ReleaseTag} (created={Created}, updated={Updated}).",
                Actor,
                LogSanitizer.Clean(result.Tag),
                result.Created,
                result.Updated);

            return Ok(result);
        }
        catch (ClientDownloadException ex)
        {
            return ToError(ex);
        }
    }

    private IActionResult ToError(ClientDownloadException ex) =>
        StatusCode(ex.StatusCode, new
        {
            status = ex.StatusCode,
            error = ex.ErrorCode,
            message = ex.Message
        });
}
