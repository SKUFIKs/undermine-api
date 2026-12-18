using System.Security.Claims;
using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using UnderMineApi.DTOs;
using UnderMineApi.Extensions;
using UnderMineApi.Services;
using UnderMineApi.Services.Security;

namespace UnderMineApi.Controllers;

/// <summary>Admin management of Ed25519 server identity keys and key revocation.</summary>
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/admin/servers/{serverId:long}/auth-keys")]
[Authorize]
[EnableRateLimiting(RateLimitingExtensions.AdminPolicy)]
public class AdminServerAuthKeysController : ControllerBase
{
    private readonly ServerAuthKeyService _keys;
    private readonly ILogger<AdminServerAuthKeysController> _logger;

    public AdminServerAuthKeysController(
        ServerAuthKeyService keys,
        ILogger<AdminServerAuthKeysController> logger)
    {
        _keys = keys;
        _logger = logger;
    }

    private string Actor =>
        LogSanitizer.Clean(User?.Identity?.Name
            ?? User?.FindFirst(ClaimTypes.Name)?.Value
            ?? "system");

    [HttpGet]
    [Authorize(Policy = Permissions.ServersView)]
    public async Task<IActionResult> Get(
        long serverId,
        [FromQuery] bool includeRevoked = true,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var keys = await _keys.ListAsync(serverId, includeRevoked, cancellationToken);
            return Ok(new ServerAuthKeyListDto
            {
                ServerId = serverId,
                Keys = keys.ToList()
            });
        }
        catch (ServerAuthException ex)
        {
            return Error(ex);
        }
    }

    [HttpPost]
    [Authorize(Policy = Permissions.ServersEdit)]
    public async Task<IActionResult> Register(
        long serverId,
        [FromBody] RegisterServerAuthKeyRequestDto request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var key = await _keys.RegisterAsync(serverId, request, Actor, cancellationToken);
            _logger.LogInformation(
                "Admin {Actor} registered server auth key {Fingerprint} for server {ServerId}.",
                Actor,
                key.Fingerprint,
                serverId);
            return Ok(key);
        }
        catch (ServerAuthException ex)
        {
            return Error(ex);
        }
    }

    [HttpDelete("{fingerprint}")]
    [Authorize(Policy = Permissions.ServersEdit)]
    public async Task<IActionResult> Revoke(
        long serverId,
        string fingerprint,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var key = await _keys.RevokeAsync(serverId, fingerprint, Actor, cancellationToken);
            _logger.LogWarning(
                "Admin {Actor} revoked server auth key {Fingerprint} for server {ServerId}.",
                Actor,
                key.Fingerprint,
                serverId);
            return Ok(key);
        }
        catch (ServerAuthException ex)
        {
            return Error(ex);
        }
    }

    private IActionResult Error(ServerAuthException ex) =>
        StatusCode(ex.StatusCode, new
        {
            status = ex.StatusCode,
            error = ex.Code,
            message = ex.Message
        });
}
