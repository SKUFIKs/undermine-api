using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using UnderMineApi.DTOs;
using UnderMineApi.Extensions;
using UnderMineApi.Middleware;
using UnderMineApi.Options;
using UnderMineApi.Services;
using UnderMineApi.Services.Interfaces;
using UnderMineApi.Services.Security;
using UnderMineApi.Services.Telegram;

namespace UnderMineApi.Controllers;

/// <summary>
/// Moderation and administration endpoints consumed by the private Telegram bot. Every
/// endpoint resolves actorTelegramId through <see cref="TelegramAdminAccessService"/>.
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("api/internal/v1/telegram/admin")]
[EnableRateLimiting(RateLimitingExtensions.InternalBotPolicy)]
[ServiceFilter(typeof(InternalBotAuthFilter))]
public class InternalTelegramAdminController : ControllerBase
{
    private readonly TelegramAdminAccessService _access;
    private readonly IUserService _users;
    private readonly BanEvidenceService _evidence;
    private readonly ClientReportService _reports;
    private readonly ServerChatService _chat;
    private readonly MaintenanceService _maintenance;
    private readonly ConfigCacheService _cache;
    private readonly IOptions<ServerChatOptions> _chatOptions;
    private readonly ILogger<InternalTelegramAdminController> _logger;

    public InternalTelegramAdminController(
        TelegramAdminAccessService access,
        IUserService users,
        BanEvidenceService evidence,
        ClientReportService reports,
        ServerChatService chat,
        MaintenanceService maintenance,
        ConfigCacheService cache,
        IOptions<ServerChatOptions> chatOptions,
        ILogger<InternalTelegramAdminController> logger)
    {
        _access = access;
        _users = users;
        _evidence = evidence;
        _reports = reports;
        _chat = chat;
        _maintenance = maintenance;
        _cache = cache;
        _chatOptions = chatOptions;
        _logger = logger;
    }

    [HttpGet("me")]
    public async Task<IActionResult> GetMe(
        [FromQuery] long actorTelegramId,
        CancellationToken cancellationToken)
    {
        try
        {
            var actor = await _access.ResolveAnyAdminAsync(actorTelegramId, cancellationToken);
            var maintenance = await _maintenance.GetAsync(cancellationToken);

            if (maintenance && !actor.IsAdmin)
            {
                throw new TelegramAdminException(
                    StatusCodes.Status503ServiceUnavailable,
                    "MAINTENANCE",
                    "Server is under maintenance.");
            }

            int? newReportsCount = null;
            if (actor.HasPermission(Permissions.ReportsView))
                newReportsCount = await _reports.CountNewAsync(cancellationToken);

            _logger.LogDebug(
                "Telegram admin {Actor} opened admin menu (role={Role}, maintenance={Maintenance})",
                actor.Username,
                actor.Role,
                maintenance);

            return Ok(new TelegramAdminMeDto
            {
                UserId = actor.UserId,
                Username = actor.Username,
                RealName = actor.RealName,
                Role = actor.Role,
                Permissions = actor.Permissions.OrderBy(p => p, StringComparer.Ordinal).ToList(),
                MaintenanceEnabled = maintenance,
                ClientDownloadsEnabled = _cache.ClientDownloadsEnabled,
                NewReportsCount = newReportsCount
            });
        }
        catch (TelegramAdminException ex)
        {
            return ToError(ex);
        }
    }

    [HttpGet("reports")]
    public async Task<IActionResult> GetReports(
        [FromQuery] long actorTelegramId,
        [FromQuery] string? status,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 5,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await _access.ResolveAsync(
                actorTelegramId, Permissions.ReportsView, cancellationToken: cancellationToken);

            var normalized = string.IsNullOrWhiteSpace(status)
                ? "new"
                : status.Trim().ToLowerInvariant();
            if (normalized != "new" && normalized != "investigating" && normalized != "all")
            {
                throw new TelegramAdminException(
                    StatusCodes.Status400BadRequest,
                    "INVALID_STATUS",
                    "status must be new, investigating or all.");
            }

            var filter = normalized == "all" ? null : normalized;
            var result = await _reports.ListAsync(
                filter,
                Math.Max(1, page),
                Math.Clamp(pageSize <= 0 ? 5 : pageSize, 1, 20),
                cancellationToken: cancellationToken);
            return Ok(result);
        }
        catch (TelegramAdminException ex)
        {
            return ToError(ex);
        }
        catch (ClientReportException ex)
        {
            return Error(StatusCodes.Status400BadRequest, ex.Code, ex.Message);
        }
    }

    [HttpGet("reports/{reportId:long}")]
    public async Task<IActionResult> GetReport(
        long reportId,
        [FromQuery] long actorTelegramId,
        CancellationToken cancellationToken)
    {
        try
        {
            await _access.ResolveAsync(
                actorTelegramId, Permissions.ReportsView, cancellationToken: cancellationToken);
            var report = await _reports.GetDetailsAsync(reportId, cancellationToken);
            if (report == null)
                return Error(StatusCodes.Status404NotFound, "REPORT_NOT_FOUND", "Report not found.");
            return Ok(report);
        }
        catch (TelegramAdminException ex)
        {
            return ToError(ex);
        }
    }

    [HttpPatch("reports/{reportId:long}")]
    public async Task<IActionResult> UpdateReport(
        long reportId,
        [FromBody] TelegramAdminUpdateReportRequestDto? request,
        CancellationToken cancellationToken)
    {
        try
        {
            if (request == null)
                throw new TelegramAdminException(
                    StatusCodes.Status400BadRequest, "INVALID_REQUEST", "Request body is required.");

            var actor = await _access.ResolveAsync(
                request.ActorTelegramId, Permissions.ReportsManage, cancellationToken: cancellationToken);
            var updated = await _reports.UpdateAsync(
                reportId,
                request.Status,
                request.AdminNote,
                request.AdminReply,
                actor.Username,
                viaTelegram: true,
                maxNoteLength: 1000,
                maxReplyLength: 2000,
                cancellationToken: cancellationToken);
            if (updated == null)
                return Error(StatusCodes.Status404NotFound, "REPORT_NOT_FOUND", "Report not found.");
            return Ok(updated);
        }
        catch (TelegramAdminException ex)
        {
            return ToError(ex);
        }
        catch (ClientReportException ex)
        {
            return Error(StatusCodes.Status400BadRequest, ex.Code, ex.Message);
        }
    }

    [HttpGet("users/search")]
    public async Task<IActionResult> SearchUsers(
        [FromQuery] long actorTelegramId,
        [FromQuery] string? query,
        CancellationToken cancellationToken)
    {
        try
        {
            await _access.ResolveAsync(
                actorTelegramId, Permissions.UsersBan, cancellationToken: cancellationToken);
            if (string.IsNullOrWhiteSpace(query))
                return Error(StatusCodes.Status400BadRequest, "INVALID_REQUEST", "query is required.");

            var users = await _users.SearchUsersForModerationAsync(query, 10, cancellationToken);
            return Ok(users);
        }
        catch (TelegramAdminException ex)
        {
            return ToError(ex);
        }
    }

    [HttpGet("users/{userId:long}")]
    public async Task<IActionResult> GetUser(
        long userId,
        [FromQuery] long actorTelegramId,
        CancellationToken cancellationToken)
    {
        try
        {
            var actor = await _access.ResolveAsync(
                actorTelegramId, Permissions.UsersBan, cancellationToken: cancellationToken);
            var card = await _users.GetUserModerationCardAsync(userId, cancellationToken);
            if (card == null)
                return Error(StatusCodes.Status404NotFound, "USER_NOT_FOUND", "User not found.");

            var (canBan, canUnban) = TelegramAdminAccessService.GetModerationActions(
                actor, card.UserId, card.Role, card.IsBanned);
            card.CanBan = canBan;
            card.CanUnban = canUnban;
            return Ok(card);
        }
        catch (TelegramAdminException ex)
        {
            return ToError(ex);
        }
    }

    [HttpPost("users/{userId:long}/ban")]
    [RequestSizeLimit(50 * 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = 50 * 1024 * 1024)]
    public async Task<IActionResult> BanUser(
        long userId,
        [FromForm] TelegramAdminBanRequestDto? request,
        [FromForm] List<IFormFile>? evidence,
        CancellationToken cancellationToken)
    {
        try
        {
            if (request == null)
                throw new TelegramAdminException(
                    StatusCodes.Status400BadRequest, "INVALID_REQUEST", "Request form is required.");

            var actor = await _access.ResolveAsync(
                request.ActorTelegramId, Permissions.UsersBan, cancellationToken: cancellationToken);
            if (userId == actor.UserId)
            {
                throw new TelegramAdminException(
                    StatusCodes.Status400BadRequest,
                    "CANNOT_MODERATE_SELF",
                    "You cannot ban your own account.");
            }

            var target = await _users.GetUserModerationCardAsync(userId, cancellationToken);
            if (target == null)
                return Error(StatusCodes.Status404NotFound, "USER_NOT_FOUND", "User not found.");

            TelegramAdminAccessService.EnsureCanModerate(actor, userId, target.Role);

            IReadOnlyList<UploadedBanEvidence> uploaded;
            try
            {
                uploaded = await _evidence.ReadAsync(evidence, cancellationToken);
            }
            catch (BanEvidenceException ex)
            {
                return Error(StatusCodes.Status400BadRequest, ex.Code, ex.Message);
            }

            var result = await _users.BanUserAsync(
                userId,
                new BanRequestDto { Reason = request.Reason ?? string.Empty, ExpiresAt = request.ExpiresAt },
                uploaded,
                actor.Username,
                cancellationToken,
                viaTelegram: true);

            if (!result.Success)
                return MapUserOperationError(result.Error);

            var banId = await _users.GetActiveBanIdAsync(userId, cancellationToken) ?? 0;
            _logger.LogInformation(
                "Telegram admin {Actor} banned user {UserId} with {Files} evidence file(s)",
                actor.Username,
                userId,
                uploaded.Count);

            return Ok(new TelegramAdminBanResponseDto
            {
                Success = true,
                BanId = banId,
                Username = target.Username,
                ExpiresAt = request.ExpiresAt
            });
        }
        catch (TelegramAdminException ex)
        {
            return ToError(ex);
        }
    }

    [HttpPost("users/{userId:long}/unban")]
    public async Task<IActionResult> UnbanUser(
        long userId,
        [FromBody] TelegramAdminUnbanRequestDto? request,
        CancellationToken cancellationToken)
    {
        try
        {
            if (request == null)
                throw new TelegramAdminException(
                    StatusCodes.Status400BadRequest, "INVALID_REQUEST", "Request body is required.");

            var actor = await _access.ResolveAsync(
                request.ActorTelegramId, Permissions.UsersBan, cancellationToken: cancellationToken);
            if (userId == actor.UserId)
            {
                throw new TelegramAdminException(
                    StatusCodes.Status400BadRequest,
                    "CANNOT_MODERATE_SELF",
                    "You cannot unban your own account.");
            }

            var target = await _users.GetUserModerationCardAsync(userId, cancellationToken);
            if (target == null)
                return Error(StatusCodes.Status404NotFound, "USER_NOT_FOUND", "User not found.");

            TelegramAdminAccessService.EnsureCanModerate(actor, userId, target.Role);
            var removed = await _users.GetActiveBanCountAsync(userId, cancellationToken);

            var result = await _users.UnbanUserAsync(
                userId, actor.Username, cancellationToken, viaTelegram: true);
            if (!result.Success)
                return MapUserOperationError(result.Error);

            _logger.LogInformation(
                "Telegram admin {Actor} unbanned user {UserId} ({Removed} active bans)",
                actor.Username,
                userId,
                removed);

            return Ok(new TelegramAdminUnbanResponseDto
            {
                Success = true,
                Username = target.Username,
                RemovedBansCount = removed
            });
        }
        catch (TelegramAdminException ex)
        {
            return ToError(ex);
        }
    }

    [HttpGet("chat")]
    public async Task<IActionResult> GetChat(
        [FromQuery] long actorTelegramId,
        [FromQuery] long? serverId,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 15,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await _access.ResolveAsync(
                actorTelegramId, Permissions.ServersView, cancellationToken: cancellationToken);

            var servers = await _chat.GetActiveServersAsync(cancellationToken);
            var enabled = _chatOptions.Value.Enabled;
            var response = new TelegramAdminChatResponseDto
            {
                Enabled = enabled,
                Page = Math.Max(1, page),
                PageSize = Math.Clamp(pageSize <= 0 ? 15 : pageSize, 1, 50),
                Servers = servers.ToList()
            };

            if (!enabled || !serverId.HasValue || serverId.Value <= 0)
                return Ok(response);

            var result = await _chat.GetAsync(
                serverId, null, response.Page, response.PageSize, cancellationToken);
            response.Items = result.Items.Reverse().ToList();
            response.TotalCount = result.TotalCount;
            response.Page = result.Page;
            response.PageSize = result.PageSize;
            response.TotalPages = result.TotalPages;
            return Ok(response);
        }
        catch (TelegramAdminException ex)
        {
            return ToError(ex);
        }
    }

    [HttpGet("maintenance")]
    public async Task<IActionResult> GetMaintenance(
        [FromQuery] long actorTelegramId,
        CancellationToken cancellationToken)
    {
        try
        {
            await _access.ResolveAsync(
                actorTelegramId,
                requireAdminRole: true,
                cancellationToken: cancellationToken);
            return Ok(new TelegramAdminMaintenanceResponseDto
            {
                Enabled = await _maintenance.GetAsync(cancellationToken)
            });
        }
        catch (TelegramAdminException ex)
        {
            return ToError(ex);
        }
    }

    [HttpPost("maintenance")]
    public async Task<IActionResult> SetMaintenance(
        [FromBody] TelegramAdminMaintenanceRequestDto? request,
        CancellationToken cancellationToken)
    {
        try
        {
            if (request == null)
                throw new TelegramAdminException(
                    StatusCodes.Status400BadRequest, "INVALID_REQUEST", "Request body is required.");

            var actor = await _access.ResolveAsync(
                request.ActorTelegramId,
                requireAdminRole: true,
                cancellationToken: cancellationToken);
            var enabled = await _maintenance.SetAsync(
                request.Enabled, actor.Username, viaTelegram: true, cancellationToken);
            return Ok(new TelegramAdminMaintenanceResponseDto { Enabled = enabled });
        }
        catch (TelegramAdminException ex)
        {
            return ToError(ex);
        }
    }

    private IActionResult MapUserOperationError(string? error)
    {
        return error switch
        {
            "USER_NOT_FOUND" => Error(StatusCodes.Status404NotFound, error, "User not found."),
            "USER_NOT_BANNED" => Error(StatusCodes.Status400BadRequest, error, "User is not banned."),
            "INVALID_REASON" => Error(StatusCodes.Status400BadRequest, error, "Describe the reason in 10-2000 characters."),
            "INVALID_EXPIRY" => Error(StatusCodes.Status400BadRequest, error, "Choose a ban end time in the future."),
            "EVIDENCE_REQUIRED" => Error(StatusCodes.Status400BadRequest, error, "Attach at least one evidence file."),
            "TOO_MANY_EVIDENCE_FILES" => Error(StatusCodes.Status400BadRequest, error, "Attach at most 5 evidence files."),
            "EVIDENCE_INVALID" => Error(StatusCodes.Status400BadRequest, error, "Every evidence file needs a name and extension."),
            "EVIDENCE_EMPTY" => Error(StatusCodes.Status400BadRequest, error, "Evidence files must not be empty."),
            "EVIDENCE_TOO_LARGE" => Error(StatusCodes.Status400BadRequest, error, "Evidence files exceed the size limit."),
            "EVIDENCE_TYPE_NOT_ALLOWED" => Error(StatusCodes.Status400BadRequest, error, "Evidence file type is not allowed."),
            _ => Error(StatusCodes.Status500InternalServerError, "INTERNAL_ERROR", "Could not update user.")
        };
    }

    private IActionResult ToError(TelegramAdminException ex) =>
        Error(ex.StatusCode, ex.ErrorCode, ex.Message);

    private IActionResult Error(int status, string code, string message) =>
        StatusCode(status, new
        {
            status,
            error = code,
            message
        });
}
