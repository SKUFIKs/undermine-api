using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using UnderMineApi.DTOs;
using UnderMineApi.Extensions;
using UnderMineApi.Middleware;
using UnderMineApi.Services.Telegram;

namespace UnderMineApi.Controllers;

/// <summary>
/// Private API consumed by the Go Telegram bot. Authenticated with X-Internal-Token by
/// <see cref="InternalBotAuthFilter"/>; never proxied publicly by nginx.
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("api/internal/v1/telegram")]
[EnableRateLimiting(RateLimitingExtensions.InternalBotPolicy)]
[ServiceFilter(typeof(InternalBotAuthFilter))]
public class InternalTelegramController : ControllerBase
{
    private readonly ITelegramVerificationService _telegram;
    private readonly ILogger<InternalTelegramController> _logger;

    public InternalTelegramController(
        ITelegramVerificationService telegram,
        ILogger<InternalTelegramController> logger)
    {
        _telegram = telegram;
        _logger = logger;
    }

    [HttpPost("issue-code")]
    public async Task<IActionResult> IssueCode(
        [FromBody] TelegramIssueCodeRequestDto request,
        CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid ||
            string.IsNullOrWhiteSpace(request.LinkToken) ||
            request.TelegramId <= 0)
        {
            return BadRequest(new
            {
                status = StatusCodes.Status400BadRequest,
                error = "INVALID_REQUEST",
                message = "linkToken and a positive telegramId are required."
            });
        }

        var result = await _telegram.IssueCodeAsync(
            request.LinkToken,
            request.TelegramId,
            request.TelegramUsername,
            cancellationToken);

        if (!result.Success)
        {
            var status = result.Error switch
            {
                "CHALLENGE_NOT_FOUND" => StatusCodes.Status404NotFound,
                "USER_NOT_FOUND" => StatusCodes.Status404NotFound,
                "CHALLENGE_EXPIRED" => StatusCodes.Status410Gone,
                "CHALLENGE_ALREADY_USED" => StatusCodes.Status409Conflict,
                "TELEGRAM_ALREADY_LINKED" => StatusCodes.Status409Conflict,
                "ACCOUNT_ALREADY_LINKED" => StatusCodes.Status409Conflict,
                "INVALID_REQUEST" => StatusCodes.Status400BadRequest,
                "TELEGRAM_BOT_DISABLED" => StatusCodes.Status503ServiceUnavailable,
                _ => StatusCodes.Status500InternalServerError
            };

            _logger.LogWarning(
                "Telegram issue-code failed: {Error} for telegram {TelegramId}",
                result.Error,
                request.TelegramId);

            return StatusCode(status, new
            {
                status,
                error = result.Error ?? "INTERNAL_ERROR",
                message = result.Message ?? "Could not issue a verification code."
            });
        }

        return Ok(new TelegramIssueCodeResponseDto
        {
            Code = result.Code ?? string.Empty,
            ExpiresAt = result.ExpiresAt ?? DateTime.UtcNow,
            ExpiresInSeconds = result.ExpiresInSeconds,
            Username = result.Username ?? string.Empty,
            RealName = result.RealName ?? string.Empty,
            Purpose = result.Purpose ?? string.Empty
        });
    }

    [HttpGet("users/{telegramId:long}")]
    public async Task<IActionResult> GetUserByTelegramId(
        long telegramId,
        CancellationToken cancellationToken)
    {
        if (telegramId <= 0)
        {
            return BadRequest(new
            {
                status = StatusCodes.Status400BadRequest,
                error = "INVALID_REQUEST",
                message = "telegramId must be positive."
            });
        }

        var user = await _telegram.GetUserByTelegramIdAsync(telegramId, cancellationToken);

        if (user == null)
        {
            return NotFound(new
            {
                status = StatusCodes.Status404NotFound,
                error = "USER_NOT_FOUND",
                message = "No user is linked to this Telegram account."
            });
        }

        return Ok(user);
    }
}
