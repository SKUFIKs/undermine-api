using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using UnderMineApi.DTOs;
using UnderMineApi.Extensions;
using UnderMineApi.Middleware;
using UnderMineApi.Services;

namespace UnderMineApi.Controllers;

/// <summary>
/// Public lookup of active Ed25519 keys for active servers. Launchers use this to verify
/// that a v3 server challenge was signed by a key registered for the claimed serverId.
/// </summary>
[ApiController]
[Route("api/v1.0")]
[EnableRateLimiting(RateLimitingExtensions.ApiPolicy)]
public class ServerAuthKeysController : ControllerBase
{
    private readonly ServerAuthKeyService _keys;

    public ServerAuthKeysController(ServerAuthKeyService keys)
    {
        _keys = keys;
    }

    [HttpGet("servers/{id:long}/auth-keys")]
    [AllowAnonymous]
    public async Task<IActionResult> GetActiveKeys(
        long id,
        CancellationToken cancellationToken = default)
    {
        try
        {
            Response.Headers.CacheControl = "public, max-age=60";
            return Ok(await _keys.GetPublicKeysAsync(id, cancellationToken));
        }
        catch (ServerAuthException ex)
        {
            return StatusCode(ex.StatusCode, new
            {
                status = ex.StatusCode,
                error = ex.Code,
                message = ex.Message
            });
        }
    }

    /// <summary>
    /// Automatic self-registration for game servers. Protected by a shared
    /// <c>X-Internal-Token</c>; repeated calls with the same key are idempotent.
    /// </summary>
    [HttpPost("servers/{id:long}/auth-keys")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitingExtensions.ServerAuthKeyRegistrationPolicy)]
    [ServiceFilter(typeof(ServerAuthRegistrationAuthFilter))]
    public async Task<IActionResult> Register(
        long id,
        [FromBody] RegisterServerAuthKeyRequestDto request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            Response.Headers.CacheControl = "no-store";
            var key = await _keys.EnsureRegisteredAsync(
                id,
                request,
                $"server:{id}",
                cancellationToken);
            return Ok(key);
        }
        catch (ServerAuthException ex)
        {
            return StatusCode(ex.StatusCode, new
            {
                status = ex.StatusCode,
                error = ex.Code,
                message = ex.Message
            });
        }
    }
}
