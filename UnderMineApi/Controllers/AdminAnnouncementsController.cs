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

/// <summary>
/// Admin management of information announcements and delivery to known Telegram chats or
/// directly to linked player accounts.
/// </summary>
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/admin/announcements")]
[Authorize]
[EnableRateLimiting(RateLimitingExtensions.AdminPolicy)]
public sealed class AdminAnnouncementsController : ControllerBase
{
    private readonly InformationAnnouncementService _announcements;
    private readonly ApplicationAnnouncementService _chats;

    public AdminAnnouncementsController(
        InformationAnnouncementService announcements,
        ApplicationAnnouncementService chats)
    {
        _announcements = announcements;
        _chats = chats;
    }

    private string Actor =>
        LogSanitizer.Clean(
            User?.Identity?.Name ??
            User?.FindFirst(ClaimTypes.Name)?.Value ??
            "system");

    [HttpGet]
    [Authorize(Policy = Permissions.AnnouncementsView)]
    public async Task<IActionResult> List(CancellationToken cancellationToken = default)
    {
        return Ok(await _announcements.ListAsync(cancellationToken));
    }

    [HttpGet("chats")]
    [Authorize(Policy = Permissions.AnnouncementsView)]
    public async Task<IActionResult> ListChats(CancellationToken cancellationToken = default)
    {
        return Ok(await _chats.ListChatsAsync(cancellationToken));
    }

    [HttpPost("chats")]
    [Authorize(Policy = Permissions.AnnouncementsManage)]
    public async Task<IActionResult> UpsertChat(
        [FromBody] AnnouncementChatWriteDto request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return Ok(await _chats.UpsertChatAsync(request, Actor, cancellationToken));
        }
        catch (ApplicationOperationException ex)
        {
            return Error(ex);
        }
    }

    [HttpDelete("chats/{chatId:long}")]
    [Authorize(Policy = Permissions.AnnouncementsManage)]
    public async Task<IActionResult> DeleteChat(
        long chatId,
        CancellationToken cancellationToken = default)
    {
        var deleted = await _chats.RemoveChatAsync(chatId, Actor, cancellationToken);
        return deleted
            ? Ok(new { message = "Announcement chat removed." })
            : NotFoundError("CHAT_NOT_FOUND", "Telegram chat not found.");
    }

    [HttpPost]
    [Authorize(Policy = Permissions.AnnouncementsManage)]
    public async Task<IActionResult> Create(
        [FromBody] InformationAnnouncementWriteDto request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var created = await _announcements.CreateAsync(request, Actor, cancellationToken);
            return Created($"/api/v1.0/admin/announcements/{created.Id}", created);
        }
        catch (ApplicationOperationException ex)
        {
            return Error(ex);
        }
    }

    [HttpPut("{id:long}")]
    [Authorize(Policy = Permissions.AnnouncementsManage)]
    public async Task<IActionResult> Update(
        long id,
        [FromBody] InformationAnnouncementWriteDto request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var updated = await _announcements.UpdateAsync(id, request, Actor, cancellationToken);
            return updated == null
                ? NotFoundError("ANNOUNCEMENT_NOT_FOUND", "Information announcement not found.")
                : Ok(updated);
        }
        catch (ApplicationOperationException ex)
        {
            return Error(ex);
        }
    }

    [HttpDelete("{id:long}")]
    [Authorize(Policy = Permissions.AnnouncementsManage)]
    public async Task<IActionResult> Delete(
        long id,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var deleted = await _announcements.DeleteAsync(id, Actor, cancellationToken);
            return deleted
                ? Ok(new { message = "Announcement deleted." })
                : NotFoundError("ANNOUNCEMENT_NOT_FOUND", "Information announcement not found.");
        }
        catch (ApplicationOperationException ex)
        {
            return Error(ex);
        }
    }

    [HttpPost("{id:long}/send")]
    [Authorize(Policy = Permissions.AnnouncementsManage)]
    public async Task<IActionResult> Send(
        long id,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return Ok(await _announcements.SendAsync(id, Actor, cancellationToken));
        }
        catch (ApplicationOperationException ex)
        {
            return Error(ex);
        }
    }

    private IActionResult Error(ApplicationOperationException ex) =>
        StatusCode(ex.StatusCode, new
        {
            error = ex.ErrorCode,
            message = ex.Message
        });

    private IActionResult NotFoundError(string code, string message) =>
        NotFound(new { error = code, message });
}
