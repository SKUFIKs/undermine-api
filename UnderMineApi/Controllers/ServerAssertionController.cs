using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using UnderMineApi.DTOs;
using UnderMineApi.Extensions;
using UnderMineApi.Options;
using UnderMineApi.Services;

namespace UnderMineApi.Controllers;

/// <summary>
/// Protocol v3 server authentication endpoints:
/// <list type="bullet">
///   <item>issue a short-lived server-scoped proof using the user's API bearer token;</item>
///   <item>redeem that proof from the game server exactly once;</item>
///   <item>publish the API proof-signing JWKS.</item>
/// </list>
/// The proof is signed with ES256 and has aud=serverId; it is never accepted by regular
/// user endpoints, and a regular user JWT is never accepted as a proof.
/// </summary>
[ApiController]
[Route("api/v1.0/auth/server-assertion")]
public class ServerAssertionController : ControllerBase
{
    private readonly ServerAssertionService _assertions;
    private readonly ServerProofTokenService _proofTokens;
    private readonly ServerAuthOptions _options;
    private readonly ILogger<ServerAssertionController> _logger;

    public ServerAssertionController(
        ServerAssertionService assertions,
        ServerProofTokenService proofTokens,
        IOptions<ServerAuthOptions> options,
        ILogger<ServerAssertionController> logger)
    {
        _assertions = assertions;
        _proofTokens = proofTokens;
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>Feature negotiation for launchers and authmod servers.</summary>
    [HttpGet]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitingExtensions.ApiPolicy)]
    public IActionResult GetCapabilities() => Ok(new
    {
        protocolVersion = 3,
        supportedProtocolVersions = new[] { 3 },
        proofAlgorithm = "ES256",
        proofTtlSeconds = _options.ProofTtlSeconds,
        jwksUrl = "/api/v1.0/auth/server-assertion/jwks",
        requireChallengeSignature = _options.RequireChallengeSignature,
        legacyUserTokenValidationEnabled = _options.LegacyUserTokenValidationEnabled
    });

    [HttpPost]
    [Authorize]
    [EnableRateLimiting(RateLimitingExtensions.ServerAssertionPolicy)]
    public async Task<IActionResult> Issue(
        [FromBody] ServerAssertionRequestDto request,
        CancellationToken cancellationToken = default)
    {
        var userIdValue = User.FindFirst("UserId")?.Value
                          ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (!long.TryParse(userIdValue, out var userId) || userId <= 0)
        {
            return Unauthorized(new
            {
                status = StatusCodes.Status401Unauthorized,
                error = "INVALID_TOKEN",
                message = "Token does not contain a user id."
            });
        }

        try
        {
            var jwtRole = User.FindFirst(ClaimTypes.Role)?.Value ?? User.FindFirst("role")?.Value;
            var tokenVersionValue = User.FindFirst("token_version")?.Value;
            var jwtTokenVersion = int.TryParse(tokenVersionValue, out var parsedVersion)
                ? parsedVersion
                : 0;
            var result = await _assertions.IssueAsync(
                userId, request, cancellationToken, jwtRole, jwtTokenVersion);
            return Ok(result);
        }
        catch (ServerAuthException ex)
        {
            _logger.LogWarning(
                "Server assertion denied for user {UserId}: {Code}",
                userId,
                ex.Code);
            return Error(ex);
        }
    }

    [HttpPost("validate")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitingExtensions.ServerProofValidationPolicy)]
    public async Task<IActionResult> Validate(
        [FromBody] ServerProofValidationRequestDto request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await _assertions.ValidateAsync(request, cancellationToken);
            return Ok(result);
        }
        catch (ServerAuthException ex)
        {
            _logger.LogWarning("Server proof validation failed: {Code}", ex.Code);
            return StatusCode(ex.StatusCode, new
            {
                valid = false,
                status = ex.StatusCode,
                error = ex.Code,
                message = ex.Message,
                reason = ex.Reason,
                expires_at = ex.ExpiresAt
            });
        }
    }

    [HttpGet("jwks")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitingExtensions.ApiPolicy)]
    public async Task<IActionResult> GetJwks(CancellationToken cancellationToken = default)
    {
        Response.Headers.CacheControl = "public, max-age=300";
        return Ok(await _proofTokens.GetJwksAsync(cancellationToken));
    }

    private IActionResult Error(ServerAuthException ex)
    {
        if (ex.StatusCode == StatusCodes.Status429TooManyRequests)
            Response.Headers.RetryAfter = "60";

        return StatusCode(ex.StatusCode, new
        {
            status = ex.StatusCode,
            error = ex.Code,
            message = ex.Message,
            reason = ex.Reason,
            expires_at = ex.ExpiresAt
        });
    }
}
