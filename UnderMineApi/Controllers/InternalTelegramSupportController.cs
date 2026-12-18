using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using UnderMineApi.DTOs;
using UnderMineApi.Extensions;
using UnderMineApi.Middleware;
using UnderMineApi.Services;
using UnderMineApi.Services.Telegram;

namespace UnderMineApi.Controllers;

/// <summary>
/// Internal Telegram support API consumed by the bot. Same X-Internal-Token auth and
/// internal rate limit as the rest of /api/internal/v1/telegram/*. Message texts are
/// never logged here.
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("api/internal/v1/telegram/support")]
[EnableRateLimiting(RateLimitingExtensions.InternalBotPolicy)]
[ServiceFilter(typeof(InternalBotAuthFilter))]
public class InternalTelegramSupportController : ControllerBase
{
    private readonly TelegramSupportService _support;
    private readonly ILogger<InternalTelegramSupportController> _logger;

    public InternalTelegramSupportController(
        TelegramSupportService support,
        ILogger<InternalTelegramSupportController> logger)
    {
        _support = support;
        _logger = logger;
    }

    [HttpGet("status")]
    public async Task<IActionResult> GetStatus(
        [FromQuery] long telegramId,
        CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await _support.GetStatusAsync(telegramId, cancellationToken));
        }
        catch (SupportTicketException ex)
        {
            return ToError(ex);
        }
    }

    [HttpPost("tickets")]
    public async Task<IActionResult> CreateTicket(
        [FromBody] SupportCreateTicketRequestDto request,
        CancellationToken cancellationToken)
    {
        try
        {
            var ticket = await _support.CreateTicketAsync(request, cancellationToken);
            _logger.LogInformation(
                "Support ticket {TicketId} created for telegram {TelegramId} (status={Status})",
                ticket.TicketId,
                request.TelegramId,
                ticket.Status);
            return Ok(ticket);
        }
        catch (SupportTicketException ex)
        {
            _logger.LogWarning(
                "Support ticket creation rejected for telegram {TelegramId}: {Error}",
                request.TelegramId,
                ex.ErrorCode);
            return ToError(ex);
        }
    }

    [HttpPatch("tickets/{id:int}/group-message")]
    public async Task<IActionResult> SetGroupMessage(
        int id,
        [FromBody] SupportGroupMessageUpdateDto request,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await _support.SetGroupMessageAsync(id, request, cancellationToken);
            _logger.LogInformation(
                "Support ticket {TicketId} group message saved (chat={GroupChatId}, message={GroupMessageId})",
                result.TicketId,
                result.GroupChatId,
                result.GroupMessageId);
            return Ok(result);
        }
        catch (SupportTicketException ex)
        {
            return ToError(ex);
        }
    }

    [HttpPost("tickets/{id:int}/user-message")]
    public async Task<IActionResult> AppendUserMessage(
        int id,
        [FromBody] SupportUserMessageRequestDto request,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await _support.AppendUserMessageAsync(id, request, cancellationToken);
            _logger.LogInformation(
                "Support ticket {TicketId} user message appended for telegram {TelegramId} (status={Status}, consecutive={Consecutive})",
                result.TicketId,
                request.TelegramId,
                result.Status,
                result.ConsecutiveUserMessages);
            return Ok(result);
        }
        catch (SupportTicketException ex)
        {
            _logger.LogWarning(
                "Support ticket {TicketId} user message rejected: {Error}",
                id,
                ex.ErrorCode);
            return ToError(ex);
        }
    }

    [HttpGet("tickets/{id:int}")]
    public async Task<IActionResult> GetTicket(
        int id,
        [FromQuery] long actorTelegramId,
        CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await _support.GetTicketAsync(id, actorTelegramId, cancellationToken));
        }
        catch (SupportTicketException ex)
        {
            return ToError(ex);
        }
    }

    [HttpPost("tickets/{id:int}/admin-reply")]
    public async Task<IActionResult> AddAdminReply(
        int id,
        [FromBody] SupportAdminReplyRequestDto request,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await _support.AddAdminReplyAsync(id, request, cancellationToken);
            _logger.LogInformation(
                "Support ticket {TicketId} admin reply saved by telegram {ActorTelegramId} (status={Status}, delivered={Delivered})",
                result.TicketId,
                request.ActorTelegramId,
                result.Status,
                result.Delivered);
            return Ok(result);
        }
        catch (SupportTicketException ex)
        {
            _logger.LogWarning(
                "Support ticket {TicketId} admin reply rejected: {Error}",
                id,
                ex.ErrorCode);
            return ToError(ex);
        }
    }

    [HttpPost("tickets/{id:int}/close")]
    public async Task<IActionResult> CloseTicket(
        int id,
        [FromBody] SupportCloseRequestDto request,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await _support.CloseTicketAsync(id, request, cancellationToken);
            _logger.LogInformation(
                "Support ticket {TicketId} closed by telegram {ActorTelegramId}",
                result.TicketId,
                request.ActorTelegramId);
            return Ok(result);
        }
        catch (SupportTicketException ex)
        {
            _logger.LogWarning(
                "Support ticket {TicketId} close rejected: {Error}",
                id,
                ex.ErrorCode);
            return ToError(ex);
        }
    }

    [HttpPatch("tickets/{id:int}/messages/{messageId:long}/delivery")]
    public async Task<IActionResult> UpdateDelivery(
        int id,
        long messageId,
        [FromBody] SupportDeliveryUpdateDto request,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await _support.UpdateDeliveryAsync(
                id, messageId, request, cancellationToken);
            _logger.LogInformation(
                "Support ticket {TicketId} message {MessageId} delivery={Delivered}",
                result.TicketId,
                result.MessageId,
                result.Delivered);
            return Ok(result);
        }
        catch (SupportTicketException ex)
        {
            return ToError(ex);
        }
    }

    private IActionResult ToError(SupportTicketException ex)
    {
        var payload = new Dictionary<string, object?>
        {
            ["status"] = ex.StatusCode,
            ["error"] = ex.ErrorCode,
            ["message"] = ex.Message
        };

        if (ex.Extra != null)
        {
            foreach (var pair in ex.Extra)
                payload[pair.Key] = pair.Value;
        }

        return StatusCode(ex.StatusCode, payload);
    }
}
