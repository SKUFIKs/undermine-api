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

[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/admin/applications")]
[Authorize]
[EnableRateLimiting(RateLimitingExtensions.AdminPolicy)]
public sealed class AdminApplicationsController : ControllerBase
{
    private readonly ApplicationCampaignService _campaigns;
    private readonly ApplicationService _applications;
    private readonly ApplicationAnnouncementService? _announcements;
    private readonly ILogger<AdminApplicationsController> _logger;

    public AdminApplicationsController(
        ApplicationCampaignService campaigns,
        ApplicationService applications,
        ILogger<AdminApplicationsController> logger,
        ApplicationAnnouncementService? announcements = null)
    {
        _campaigns = campaigns;
        _applications = applications;
        _logger = logger;
        _announcements = announcements;
    }

    private string Actor =>
        LogSanitizer.Clean(
            User?.Identity?.Name ??
            User?.FindFirst(ClaimTypes.Name)?.Value ??
            "system");

    [HttpGet("campaigns")]
    [Authorize(Policy = Permissions.ApplicationsView)]
    public async Task<IActionResult> ListCampaigns(
        [FromQuery] string? status = null,
        [FromQuery] string? query = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return Ok(await _campaigns.ListCampaignsAsync(status, query, cancellationToken));
        }
        catch (ApplicationOperationException ex)
        {
            return Error(ex);
        }
    }

    [HttpGet("campaigns/{id:long}")]
    [Authorize(Policy = Permissions.ApplicationsView)]
    public async Task<IActionResult> GetCampaign(long id, CancellationToken cancellationToken = default)
    {
        var campaign = await _campaigns.GetCampaignAsync(id, cancellationToken);
        return campaign == null ? NotFoundError("CAMPAIGN_NOT_FOUND", "Application campaign not found.") : Ok(campaign);
    }

    [HttpPost("campaigns")]
    [Authorize(Policy = Permissions.ApplicationsManage)]
    public async Task<IActionResult> CreateCampaign(
        [FromBody] ApplicationCampaignWriteDto request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var campaign = await _campaigns.CreateCampaignAsync(request, Actor, cancellationToken);
            return Created($"/api/v1.0/admin/applications/campaigns/{campaign.Id}", campaign);
        }
        catch (ApplicationOperationException ex)
        {
            return Error(ex);
        }
    }

    [HttpPut("campaigns/{id:long}")]
    [Authorize(Policy = Permissions.ApplicationsManage)]
    public async Task<IActionResult> UpdateCampaign(
        long id,
        [FromBody] ApplicationCampaignWriteDto request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var campaign = await _campaigns.UpdateCampaignAsync(id, request, Actor, cancellationToken);
            return campaign == null ? NotFoundError("CAMPAIGN_NOT_FOUND", "Application campaign not found.") : Ok(campaign);
        }
        catch (ApplicationOperationException ex)
        {
            return Error(ex);
        }
    }

    [HttpDelete("campaigns/{id:long}")]
    [Authorize(Policy = Permissions.ApplicationsManage)]
    public async Task<IActionResult> DeleteCampaign(long id, CancellationToken cancellationToken = default)
    {
        try
        {
            var deleted = await _campaigns.DeleteCampaignAsync(id, Actor, cancellationToken);
            return deleted ? Ok(new { message = "Campaign deleted." }) : NotFoundError("CAMPAIGN_NOT_FOUND", "Application campaign not found.");
        }
        catch (ApplicationOperationException ex)
        {
            return Error(ex);
        }
    }

    [HttpPost("campaigns/{id:long}/clone")]
    [Authorize(Policy = Permissions.ApplicationsManage)]
    public async Task<IActionResult> CloneCampaign(long id, CancellationToken cancellationToken = default)
    {
        try
        {
            return Ok(await _campaigns.CloneCampaignAsync(id, Actor, cancellationToken));
        }
        catch (ApplicationOperationException ex)
        {
            return Error(ex);
        }
    }

    [HttpPost("campaigns/{id:long}/status")]
    [Authorize(Policy = Permissions.ApplicationsManage)]
    public async Task<IActionResult> SetCampaignStatus(
        long id,
        [FromBody] ApplicationCampaignStatusDto request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var campaign = await _campaigns.SetStatusAsync(id, request?.Status, Actor, cancellationToken);
            return campaign == null ? NotFoundError("CAMPAIGN_NOT_FOUND", "Application campaign not found.") : Ok(campaign);
        }
        catch (ApplicationOperationException ex)
        {
            return Error(ex);
        }
    }

    [HttpGet("campaigns/{id:long}/questions")]
    [Authorize(Policy = Permissions.ApplicationsView)]
    public async Task<IActionResult> GetQuestions(long id, CancellationToken cancellationToken = default)
    {
        try
        {
            return Ok(await _campaigns.GetQuestionsAsync(id, cancellationToken));
        }
        catch (ApplicationOperationException ex)
        {
            return Error(ex);
        }
    }

    [HttpGet("campaigns/{id:long}/summary")]
    [Authorize(Policy = Permissions.ApplicationsView)]
    public async Task<IActionResult> GetCampaignSummary(
        long id,
        [FromQuery] int textLimit = 50,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return Ok(await _applications.GetCampaignSummaryAsync(
                id,
                textLimit,
                cancellationToken));
        }
        catch (ApplicationOperationException ex)
        {
            return Error(ex);
        }
    }

    [HttpPost("campaigns/{id:long}/questions")]
    [Authorize(Policy = Permissions.ApplicationsManage)]
    public async Task<IActionResult> CreateQuestion(
        long id,
        [FromBody] ApplicationQuestionWriteDto request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return Ok(await _campaigns.CreateQuestionAsync(id, request, Actor, cancellationToken));
        }
        catch (ApplicationOperationException ex)
        {
            return Error(ex);
        }
    }

    [HttpPut("campaigns/{id:long}/questions/{questionId:long}")]
    [Authorize(Policy = Permissions.ApplicationsManage)]
    public async Task<IActionResult> UpdateQuestion(
        long id,
        long questionId,
        [FromBody] ApplicationQuestionWriteDto request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var question = await _campaigns.UpdateQuestionAsync(id, questionId, request, Actor, cancellationToken);
            return question == null ? NotFoundError("QUESTION_NOT_FOUND", "Application question not found.") : Ok(question);
        }
        catch (ApplicationOperationException ex)
        {
            return Error(ex);
        }
    }

    [HttpDelete("campaigns/{id:long}/questions/{questionId:long}")]
    [Authorize(Policy = Permissions.ApplicationsManage)]
    public async Task<IActionResult> DeleteQuestion(
        long id,
        long questionId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await _campaigns.DeleteQuestionAsync(id, questionId, Actor, cancellationToken);
            return result == null
                ? NotFoundError("QUESTION_NOT_FOUND", "Application question not found.")
                : Ok(result);
        }
        catch (ApplicationOperationException ex)
        {
            return Error(ex);
        }
    }

    [HttpPost("campaigns/{id:long}/questions/{questionId:long}/restore")]
    [Authorize(Policy = Permissions.ApplicationsManage)]
    public async Task<IActionResult> RestoreQuestion(
        long id,
        long questionId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var question = await _campaigns.RestoreQuestionAsync(id, questionId, Actor, cancellationToken);
            return question == null
                ? NotFoundError("QUESTION_NOT_FOUND", "Application question not found.")
                : Ok(question);
        }
        catch (ApplicationOperationException ex)
        {
            return Error(ex);
        }
    }

    [HttpPost("campaigns/{id:long}/questions/reorder")]
    [Authorize(Policy = Permissions.ApplicationsManage)]
    public async Task<IActionResult> ReorderQuestions(
        long id,
        [FromBody] ApplicationQuestionsReorderDto request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return Ok(await _campaigns.ReorderQuestionsAsync(id, request, Actor, cancellationToken));
        }
        catch (ApplicationOperationException ex)
        {
            return Error(ex);
        }
    }

    [HttpGet("announcement-chats")]
    [Authorize(Policy = Permissions.ApplicationsManage)]
    public async Task<IActionResult> ListAnnouncementChats(CancellationToken cancellationToken = default)
    {
        if (_announcements == null)
            return Error(new ApplicationOperationException(
                StatusCodes.Status503ServiceUnavailable,
                "TELEGRAM_DISABLED",
                "Announcement chats are not configured."));
        return Ok(await _announcements.ListChatsAsync(cancellationToken));
    }

    [HttpPost("announcement-chats")]
    [Authorize(Policy = Permissions.ApplicationsManage)]
    public async Task<IActionResult> UpsertAnnouncementChat(
        [FromBody] AnnouncementChatWriteDto request,
        CancellationToken cancellationToken = default)
    {
        if (_announcements == null)
            return Error(new ApplicationOperationException(
                StatusCodes.Status503ServiceUnavailable,
                "TELEGRAM_DISABLED",
                "Announcement chats are not configured."));
        try
        {
            return Ok(await _announcements.UpsertChatAsync(request, Actor, cancellationToken));
        }
        catch (ApplicationOperationException ex)
        {
            return Error(ex);
        }
    }

    [HttpDelete("announcement-chats/{chatId:long}")]
    [Authorize(Policy = Permissions.ApplicationsManage)]
    public async Task<IActionResult> DeleteAnnouncementChat(
        long chatId,
        CancellationToken cancellationToken = default)
    {
        if (_announcements == null)
            return Error(new ApplicationOperationException(
                StatusCodes.Status503ServiceUnavailable,
                "TELEGRAM_DISABLED",
                "Announcement chats are not configured."));
        var deleted = await _announcements.RemoveChatAsync(chatId, Actor, cancellationToken);
        return deleted
            ? Ok(new { message = "Announcement chat removed." })
            : NotFoundError("CHAT_NOT_FOUND", "Telegram chat not found.");
    }

    [HttpPost("campaigns/{id:long}/announce")]
    [Authorize(Policy = Permissions.ApplicationsManage)]
    public async Task<IActionResult> AnnounceCampaign(
        long id,
        [FromBody] ApplicationCampaignAnnounceRequestDto request,
        CancellationToken cancellationToken = default)
    {
        if (_announcements == null)
            return Error(new ApplicationOperationException(
                StatusCodes.Status503ServiceUnavailable,
                "TELEGRAM_DISABLED",
                "Announcement chats are not configured."));
        try
        {
            return Ok(await _announcements.AnnounceCampaignAsync(id, request, Actor, cancellationToken));
        }
        catch (ApplicationOperationException ex)
        {
            return Error(ex);
        }
    }

    [HttpGet("applications")]
    [Authorize(Policy = Permissions.ApplicationsView)]
    public async Task<IActionResult> ListApplications(
        [FromQuery] long? campaignId = null,
        [FromQuery] string? status = null,
        [FromQuery] long? telegramId = null,
        [FromQuery] long? userId = null,
        [FromQuery] string? query = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return Ok(await _applications.ListAsync(
                campaignId, status, telegramId, userId, query, page, pageSize, cancellationToken));
        }
        catch (ApplicationOperationException ex)
        {
            return Error(ex);
        }
    }

    [HttpGet("applications/export")]
    [Authorize(Policy = Permissions.ApplicationsView)]
    public async Task<IActionResult> ExportApplications(
        [FromQuery] long? campaignId = null,
        [FromQuery] string? status = null,
        [FromQuery] long? telegramId = null,
        [FromQuery] long? userId = null,
        [FromQuery] string? query = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var bytes = await _applications.ExportCsvAsync(
                campaignId, status, telegramId, userId, query, cancellationToken);

            _logger.LogInformation("Admin {Actor} exported applications as CSV.", Actor);
            return File(
                bytes,
                "text/csv; charset=utf-8",
                $"applications-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.csv");
        }
        catch (ApplicationOperationException ex)
        {
            return Error(ex);
        }
    }

    [HttpGet("applications/{id:long}")]
    [Authorize(Policy = Permissions.ApplicationsView)]
    public async Task<IActionResult> GetApplication(long id, CancellationToken cancellationToken = default)
    {
        var application = await _applications.GetDetailsAsync(id, cancellationToken);
        return application == null
            ? NotFoundError("APPLICATION_NOT_FOUND", "Application not found.")
            : Ok(application);
    }

    [HttpPost("applications/{id:long}/review")]
    [Authorize(Policy = Permissions.ApplicationsManage)]
    public async Task<IActionResult> ReviewApplication(
        long id,
        [FromBody] ApplicationReviewDto? request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var application = await _applications.ReviewAsync(
                id, request ?? new ApplicationReviewDto(), Actor, cancellationToken);
            return application == null
                ? NotFoundError("APPLICATION_NOT_FOUND", "Application not found.")
                : Ok(application);
        }
        catch (ApplicationOperationException ex)
        {
            return Error(ex);
        }
    }

    [HttpPatch("applications/{id:long}/note")]
    [Authorize(Policy = Permissions.ApplicationsManage)]
    public async Task<IActionResult> UpdateApplicationNote(
        long id,
        [FromBody] ApplicationNoteUpdateDto request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var updated = await _applications.UpdateNoteAsync(id, request, Actor, cancellationToken);
            return updated
                ? Ok(new { message = "Application note updated." })
                : NotFoundError("APPLICATION_NOT_FOUND", "Application not found.");
        }
        catch (ApplicationOperationException ex)
        {
            return Error(ex);
        }
    }

    [HttpPost("applications/{id:long}/decision")]
    [Authorize(Policy = Permissions.ApplicationsManage)]
    public async Task<IActionResult> DecideApplication(
        long id,
        [FromBody] ApplicationDecisionDto request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await _applications.DecideAsync(id, request, Actor, cancellationToken);
            return result == null
                ? NotFoundError("APPLICATION_NOT_FOUND", "Application not found.")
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

    private IActionResult NotFoundError(string code, string message) =>
        NotFound(new { status = StatusCodes.Status404NotFound, error = code, message });
}
