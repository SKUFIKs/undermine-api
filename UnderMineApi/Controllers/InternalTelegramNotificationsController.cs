using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using UnderMineApi.DTOs;
using UnderMineApi.Extensions;
using UnderMineApi.Middleware;
using UnderMineApi.Models;
using UnderMineApi.Services.Telegram;

namespace UnderMineApi.Controllers;

/// <summary>
/// Private notification outbox and subscription API used by the Go bot pull-worker.
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("api/internal/v1/telegram")]
[EnableRateLimiting(RateLimitingExtensions.InternalBotPolicy)]
[ServiceFilter(typeof(InternalBotAuthFilter))]
public class InternalTelegramNotificationsController : ControllerBase
{
    private static readonly HashSet<string> AllowedOutcomes = new(StringComparer.OrdinalIgnoreCase)
    {
        "sent", "retry", "failed", "blocked"
    };

    private readonly TelegramNotificationService _notifications;

    public InternalTelegramNotificationsController(TelegramNotificationService notifications)
    {
        _notifications = notifications;
    }

    [HttpPost("notifications/lease")]
    public async Task<IActionResult> Lease(
        [FromBody] TelegramNotificationLeaseRequestDto? request,
        CancellationToken cancellationToken)
    {
        if (!_notifications.Enabled)
            return Error(StatusCodes.Status503ServiceUnavailable, "TELEGRAM_BOT_DISABLED",
                "Telegram bot integration is disabled.");

        if (request == null || request.Limit < 0 || request.LeaseSeconds < 0)
            return Error(StatusCodes.Status400BadRequest, "INVALID_REQUEST",
                "limit and leaseSeconds must be non-negative.");

        var items = await _notifications.LeaseAsync(
            request.Limit, request.LeaseSeconds, cancellationToken);

        return Ok(new TelegramLeaseNotificationsResponseDto { Items = items });
    }

    [HttpPost("notifications/ack")]
    public async Task<IActionResult> Ack(
        [FromBody] TelegramAckNotificationsRequestDto? request,
        CancellationToken cancellationToken)
    {
        if (!_notifications.Enabled)
            return Error(StatusCodes.Status503ServiceUnavailable, "TELEGRAM_BOT_DISABLED",
                "Telegram bot integration is disabled.");

        if (request?.Results == null)
            return Error(StatusCodes.Status400BadRequest, "INVALID_REQUEST",
                "results is required.");

        if (request.Results.Any(result => result.Id <= 0 || !AllowedOutcomes.Contains(result.Outcome ?? string.Empty)))
            return Error(StatusCodes.Status400BadRequest, "INVALID_REQUEST",
                "Each result requires a positive id and a valid outcome.");

        var processed = await _notifications.AckAsync(request.Results, cancellationToken);
        return Ok(new TelegramAckNotificationsResponseDto { Processed = processed });
    }

    [HttpGet("users/{telegramId:long}/notifications")]
    public async Task<IActionResult> GetPrefs(
        long telegramId,
        CancellationToken cancellationToken)
    {
        if (telegramId <= 0)
            return Error(StatusCodes.Status400BadRequest, "INVALID_REQUEST",
                "telegramId must be positive.");

        if (!_notifications.Enabled)
            return Error(StatusCodes.Status503ServiceUnavailable, "TELEGRAM_BOT_DISABLED",
                "Telegram bot integration is disabled.");

        var prefs = await _notifications.GetPrefsAsync(telegramId, cancellationToken);
        if (prefs == null)
            return Error(StatusCodes.Status404NotFound, "USER_NOT_FOUND",
                "No user is linked to this Telegram account.");

        return Ok(prefs);
    }

    [HttpPatch("users/{telegramId:long}/notifications")]
    public async Task<IActionResult> UpdatePrefs(
        long telegramId,
        [FromBody] TelegramUpdateNotificationPrefsRequestDto? request,
        CancellationToken cancellationToken)
    {
        if (telegramId <= 0)
            return Error(StatusCodes.Status400BadRequest, "INVALID_REQUEST",
                "telegramId must be positive.");

        if (!_notifications.Enabled)
            return Error(StatusCodes.Status503ServiceUnavailable, "TELEGRAM_BOT_DISABLED",
                "Telegram bot integration is disabled.");

        var prefs = await _notifications.UpdatePrefsAsync(
            telegramId, request ?? new TelegramUpdateNotificationPrefsRequestDto(), cancellationToken);
        if (prefs == null)
            return Error(StatusCodes.Status404NotFound, "USER_NOT_FOUND",
                "No user is linked to this Telegram account.");

        return Ok(prefs);
    }

    private IActionResult Error(int status, string code, string message) =>
        StatusCode(status, new
        {
            status,
            error = code,
            message
        });
}
