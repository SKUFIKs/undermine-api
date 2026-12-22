using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using UnderMineApi.Data;
using UnderMineApi.Models;
using UnderMineApi.Services;
using UnderMineApi.Services.Interfaces;
using UnderMineApi.DTOs;
using System.Security.Claims;

namespace UnderMineApi.Controllers;

[ApiController]
[Route("api/v1.0")]
[Authorize]
public class ServersController : ControllerBase
{
    private readonly AppDbContext _context;
    private readonly ILogger<ServersController> _logger;
    private readonly ConfigCacheService _cache;
    private readonly BuildLinkService _buildLink;
    private readonly ServerStatusService _serverStatus;
    private readonly ServerAuthKeyService _authKeys;
    private readonly IAccessGateService? _accessGate;


    public ServersController(
        AppDbContext context,
        ILogger<ServersController> logger,
        ConfigCacheService cache,
        BuildLinkService buildLink,
        ServerStatusService serverStatus,
        ServerAuthKeyService authKeys,
        IAccessGateService? accessGate = null)
    {
        _context = context;
        _logger = logger;
        _cache = cache;
        _buildLink = buildLink;
        _serverStatus = serverStatus;
        _authKeys = authKeys;
        _accessGate = accessGate;
    }

    [HttpGet("servers")]
    public async Task<IActionResult> GetServers()
    {
        var denied = await CheckPermissionAsync(UserPermissions.ServersList, HttpContext.RequestAborted);
        if (denied != null)
            return denied;
        var requestId = HttpContext.Items.ContainsKey("RequestId") ? HttpContext.Items["RequestId"]?.ToString() : null;
        using (_logger.BeginScope(new Dictionary<string, object?> { ["RequestId"] = requestId }))
        {
            try
            {
                _logger.LogInformation("Fetching servers list");

                var source = _cache.CachedServers;

                if (source == null || !source.Any())
                {
                    _logger.LogInformation("Cache is empty, fetching servers from database");

                    source = await _context.ServerManifests
                        .AsNoTracking()
                        .Include(s => s.Config)
                        .Where(s => s.IsActive)
                        .ToListAsync();

                    _logger.LogInformation("Fetched {ServersCount} servers from database", source.Count);

                    _ = _cache.RefreshCacheAsync();
                }
                else
                {
                    _logger.LogInformation("Returning {ServersCount} servers from cache", source.Count);
                }

                var primaryKeys = await _authKeys.GetPrimaryPublicKeysAsync(
                    source.Select(m => m.Id), HttpContext?.RequestAborted ?? CancellationToken.None);
                var response = source.Select(m =>
                {
                    primaryKeys.TryGetValue(m.Id, out var authKey);
                    return new ServerList(
                        m.Id.ToString(),
                        m.ServerName,
                        m.AppVersion,
                        m.LoaderType,
                        m.IpAddress,
                        null,
                        authKey?.PublicKey,
                        authKey?.Fingerprint
                    );
                });

                _logger.LogInformation("Returned servers list. Count: {ServersCount}", response.Count());

                return Ok(response);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error fetching servers list: {ErrorMessage}", ex.Message);
                return StatusCode(500, new { Error = "INTERNAL_ERROR" });
            }
        }
    }

    /// <summary>Latest Server List Ping state for every active server.</summary>
    [HttpGet("servers/status")]
    public async Task<IActionResult> GetServerStatuses(CancellationToken cancellationToken = default)
    {
        var denied = await CheckPermissionAsync(UserPermissions.ServersList, cancellationToken);
        if (denied != null)
            return denied;
        try
        {
            var statuses = await _serverStatus.GetActiveStatusesAsync(cancellationToken);
            return Ok(statuses);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error fetching server statuses: {ErrorMessage}", ex.Message);
            return StatusCode(500, new { Error = "INTERNAL_ERROR" });
        }
    }

    [HttpGet("servers/{id:long}")]
    public async Task<IActionResult> GetServerDetails(long id)
    {
        var denied = await CheckPermissionAsync(UserPermissions.ServersList, HttpContext.RequestAborted);
        if (denied != null)
            return denied;
        var requestId = HttpContext.Items.ContainsKey("RequestId") ? HttpContext.Items["RequestId"]?.ToString() : null;
        using (_logger.BeginScope(new Dictionary<string, object?> { ["RequestId"] = requestId }))
        {
            try
            {
                _logger.LogInformation("Fetching server details for ID {ServerId}", id);

                var server = _cache.CachedServers.FirstOrDefault(m => m.Id == id);

                if (server == null)
                {
                    _logger.LogInformation("Server ID {ServerId} not found in cache, fetching from database", id);

                    var dbServer = await _context.ServerManifests
                        .AsNoTracking()
                        .Include(s => s.Config)
                        .FirstOrDefaultAsync(s => s.Id == id && s.IsActive);

                    if (dbServer == null)
                    {
                        _logger.LogWarning("Server ID {ServerId} not found", id);
                        return NotFound(new { Error = "SERVER_NOT_FOUND" });
                    }

                    server = dbServer;

                    _logger.LogInformation("Server ID {ServerId} found in database", id);

                    _ = _cache.RefreshCacheAsync();
                }
                else
                {
                    _logger.LogInformation("Server ID {ServerId} found in cache", id);
                }

                var primaryKeys = await _authKeys.GetPrimaryPublicKeysAsync(
                    new[] { server.Id }, HttpContext?.RequestAborted ?? CancellationToken.None);
                primaryKeys.TryGetValue(server.Id, out var authKey);

                ServerConfig? configDto = null;
                if (server.Config != null)
                {
                    configDto = new ServerConfig(
                        server.Config.TypeVersion,
                        authKey?.PublicKey,
                        authKey?.Fingerprint);
                }

                var response = new ServerList(
                    server.Id.ToString(),
                    server.ServerName,
                    server.AppVersion,
                    server.LoaderType,
                    server.IpAddress,
                    configDto,
                    authKey?.PublicKey,
                    authKey?.Fingerprint
                );

                _logger.LogInformation("Returned server details for ID {ServerId}: {ServerName}", id, server.ServerName);

                return Ok(response);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error fetching server details for ID {ServerId}: {ErrorMessage}", id, ex.Message);
                return StatusCode(500, new { Error = "INTERNAL_ERROR" });
            }
        }
    }

    [HttpGet("servers/{id}/manifest")]
    [AllowAnonymous]
    public async Task<IActionResult> GetBuildManifest(long id)
    {
        var denied = await CheckPermissionAsync(UserPermissions.DownloadBuilds, HttpContext.RequestAborted);
        if (denied != null)
            return denied;
        var requestId = HttpContext.Items.ContainsKey("RequestId") ? HttpContext.Items["RequestId"]?.ToString() : null;
        using (_logger.BeginScope(new Dictionary<string, object?> { ["RequestId"] = requestId }))
        {
            try
            {
                _logger.LogInformation("Fetching build manifest for server ID {ServerId}", id);

                var server = await _context.ServerManifests
                    .AsNoTracking()
                    .Include(s => s.Config)
                    .FirstOrDefaultAsync(s => s.Id == id);

                if (server == null)
                {
                    _logger.LogWarning("Server ID {ServerId} not found", id);
                    return NotFound(new { Error = "SERVER_NOT_FOUND" });
                }

                // null  -> auto: resolve the newest completed build with matching versions
                // ""    -> none: no manifest
                // value -> pinned: that exact build
                string? manifestJson;
                if (server.BuildId == null)
                {
                    var match = await _buildLink.FindMatchingAsync(
                        server.AppVersion, server.LoaderType, server.Config?.TypeVersion);
                    manifestJson = match?.ManifestJson ?? server.BuildManifest;
                }
                else if (server.BuildId.Length > 0)
                {
                    var build = await _buildLink.FindByIdAsync(server.BuildId);
                    manifestJson = build?.ManifestJson;
                }
                else
                {
                    manifestJson = null;
                }

                if (string.IsNullOrEmpty(manifestJson))
                {
                    _logger.LogWarning("Server ID {ServerId} has no build manifest (link: {BuildLink})", id, server.BuildId ?? "auto");
                    return NotFound(new { Error = "MANIFEST_NOT_FOUND" });
                }

                var manifest = System.Text.Json.JsonSerializer.Deserialize<BuildManifestDto>(manifestJson);

                if (manifest == null)
                {
                    _logger.LogError("Failed to deserialize build manifest for server ID {ServerId}", id);
                    return StatusCode(500, new { Error = "MANIFEST_DESERIALIZE_ERROR" });
                }

                // Old builds were generated with config/ marked FORCE_SYNC. Reclassify on
                // read so existing installs stop overwriting keybindings and other settings.
                manifest = BuildManifestService.NormalizeClientPolicies(manifest);
                var primaryKeys = await _authKeys.GetPrimaryPublicKeysAsync(
                    new[] { server.Id }, HttpContext?.RequestAborted ?? CancellationToken.None);
                primaryKeys.TryGetValue(server.Id, out var authKey);
                manifest = manifest with
                {
                    ServerPublicKey = authKey?.PublicKey ?? manifest.ServerPublicKey,
                    ServerKeyFingerprint = authKey?.Fingerprint ?? manifest.ServerKeyFingerprint
                };

                _logger.LogInformation("Returned build manifest for server ID {ServerId}: {ServerName}", id, server.ServerName);

                return Ok(manifest);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error fetching build manifest for server ID {ServerId}: {ErrorMessage}", id, ex.Message);
                return StatusCode(500, new { Error = "INTERNAL_ERROR" });
            }
        }
    }

    private async Task<IActionResult?> CheckPermissionAsync(
        string permission,
        CancellationToken cancellationToken)
    {
        if (_accessGate == null || !_accessGate.IsEnabled)
            return null;
        var rawUserId = User.FindFirstValue("UserId")
                        ?? User.FindFirstValue(ClaimTypes.NameIdentifier);
        long? userId = long.TryParse(rawUserId, out var parsed) && parsed > 0 ? parsed : null;
        var result = await _accessGate.CheckAsync(userId, null, permission, cancellationToken);
        if (result.Allowed)
            return null;
        return StatusCode(StatusCodes.Status403Forbidden, new
        {
            status = StatusCodes.Status403Forbidden,
            error = result.ErrorCode ?? "ACCESS_GATE_REQUIRED",
            message = result.Message ?? _accessGate.Message
        });
    }
}
