using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using UnderMineApi.DTOs;
using UnderMineApi.Extensions;
using UnderMineApi.Middleware;
using UnderMineApi.Services;

namespace UnderMineApi.Controllers;

[ApiController]
[AllowAnonymous]
[Route("api/internal/v1/telegram/applications")]
[EnableRateLimiting(RateLimitingExtensions.InternalBotPolicy)]
[ServiceFilter(typeof(InternalBotAuthFilter))]
public sealed class InternalTelegramApplicationsController : ControllerBase
{
    private readonly ApplicationService _applications;

    public InternalTelegramApplicationsController(ApplicationService applications)
    {
        _applications = applications;
    }

    [HttpGet("open")]
    public async Task<IActionResult> GetOpen(
        [FromQuery] long telegramId,
        CancellationToken cancellationToken = default)
    {
        if (telegramId <= 0)
            return BadRequestError("telegramId must be positive.");

        try
        {
            return Ok(await _applications.GetOpenCampaignsAsync(telegramId, cancellationToken));
        }
        catch (ApplicationOperationException ex)
        {
            return Error(ex);
        }
    }

    [HttpGet("availability")]
    public async Task<IActionResult> GetAvailability(CancellationToken cancellationToken = default)
    {
        return Ok(await _applications.GetApplicationAvailabilityAsync(cancellationToken));
    }

    [HttpGet("campaigns/{id:long}")]
    public async Task<IActionResult> GetCampaign(
        long id,
        [FromQuery] long telegramId,
        CancellationToken cancellationToken = default)
    {
        if (telegramId <= 0)
            return BadRequestError("telegramId must be positive.");

        try
        {
            var campaign = await _applications.GetCampaignForTelegramAsync(id, telegramId, cancellationToken);
            return campaign == null
                ? NotFound(new
                {
                    status = StatusCodes.Status404NotFound,
                    error = "CAMPAIGN_NOT_FOUND",
                    message = "Application campaign not found."
                })
                : Ok(campaign);
        }
        catch (ApplicationOperationException ex)
        {
            return Error(ex);
        }
    }

    [HttpPost]
    public async Task<IActionResult> Submit(
        [FromBody] TelegramApplicationSubmitDto request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return Ok(await _applications.SubmitAsync(request, cancellationToken));
        }
        catch (ApplicationOperationException ex)
        {
            return Error(ex);
        }
    }

    [HttpPost("{id:long}/withdraw")]
    public async Task<IActionResult> Withdraw(
        long id,
        [FromBody] TelegramApplicationWithdrawDto request,
        CancellationToken cancellationToken = default)
    {
        if (request == null || request.TelegramId <= 0)
            return BadRequestError("telegramId must be positive.");

        try
        {
            var result = await _applications.WithdrawAsync(id, request.TelegramId, cancellationToken);
            return result == null
                ? NotFound(new
                {
                    status = StatusCodes.Status404NotFound,
                    error = "APPLICATION_NOT_FOUND",
                    message = "Application not found."
                })
                : Ok(result);
        }
        catch (ApplicationOperationException ex)
        {
            return Error(ex);
        }
    }

    private IActionResult Error(ApplicationOperationException ex) =>
        StatusCode(ex.StatusCode, new
        {
            status = ex.StatusCode,
            error = ex.ErrorCode,
            message = ex.Message
        });

    private IActionResult BadRequestError(string message) =>
        BadRequest(new
        {
            status = StatusCodes.Status400BadRequest,
            error = "INVALID_REQUEST",
            message
        });
}
