using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using UnderMineApi.Data;
using UnderMineApi.DTOs;
using UnderMineApi.Extensions;
using UnderMineApi.Middleware;
using UnderMineApi.Services;
using UnderMineApi.Services.Interfaces;
using UnderMineApi.Services.Security;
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
    private readonly ClientDownloadService _downloads;
    private readonly AppDbContext _context;
    private readonly IUserAccessService _access;
    private readonly TelegramAdminAccessService? _adminAccess;
    private readonly TelegramBotCommandPolicyService? _commandPolicy;
    private readonly ApplicationAnnouncementService? _announcements;
    private readonly ILogger<InternalTelegramController> _logger;

    public InternalTelegramController(
        ITelegramVerificationService telegram,
        ClientDownloadService downloads,
        AppDbContext context,
        IUserAccessService access,
        ILogger<InternalTelegramController> logger,
        TelegramAdminAccessService? adminAccess = null,
        TelegramBotCommandPolicyService? commandPolicy = null,
        ApplicationAnnouncementService? announcements = null)
    {
        _telegram = telegram;
        _downloads = downloads;
        _context = context;
        _access = access;
        _adminAccess = adminAccess;
        _commandPolicy = commandPolicy;
        _announcements = announcements;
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
                "ACCOUNT_BANNED" => StatusCodes.Status403Forbidden,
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

    [HttpPost("users/{telegramId:long}/unlink")]
    public async Task<IActionResult> UnlinkUser(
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

        var result = await _telegram.UnlinkAsync(telegramId, cancellationToken);
        if (!result.Success)
        {
            var status = result.Error switch
            {
                "USER_NOT_FOUND" => StatusCodes.Status404NotFound,
                "ACCOUNT_BANNED" => StatusCodes.Status403Forbidden,
                "TELEGRAM_BOT_DISABLED" => StatusCodes.Status503ServiceUnavailable,
                "INVALID_REQUEST" => StatusCodes.Status400BadRequest,
                _ => StatusCodes.Status500InternalServerError
            };

            _logger.LogWarning(
                "Telegram unlink failed for telegram {TelegramId}: {Error}",
                telegramId,
                result.Error);

            return StatusCode(status, new
            {
                status,
                error = result.Error ?? "INTERNAL_ERROR",
                message = result.Message ?? "Could not unlink Telegram account."
            });
        }

        _logger.LogInformation("Telegram unlink succeeded for telegram {TelegramId}", telegramId);
        return Ok(new TelegramUnlinkResponseDto
        {
            Success = true,
            Username = result.Username ?? string.Empty,
            RealName = result.RealName ?? string.Empty,
            VerificationRequired = result.VerificationRequired
        });
    }

    /// <summary>
    /// Public list of active game servers for the Telegram bot. Internal fields (errors,
    /// metrics URL, IP addresses) are never projected into this response.
    /// </summary>
    [HttpGet("servers")]
    public async Task<IActionResult> GetServers(CancellationToken cancellationToken)
    {
        var servers = await _context.ServerManifests
            .AsNoTracking()
            .Include(s => s.Status)
            .Where(s => s.IsActive)
            .OrderBy(s => s.Id)
            .ToListAsync(cancellationToken);

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var response = new TelegramServersResponseDto
        {
            Servers = servers.Select(server =>
            {
                var status = server.Status;
                var isOnline = status?.IsOnline ?? false;
                long? uptimeSeconds = null;
                if (isOnline)
                {
                    uptimeSeconds = status!.UptimeSeconds;
                    if (uptimeSeconds == null && status.OnlineSince.HasValue)
                    {
                        uptimeSeconds = Math.Max(0, now - status.OnlineSince.Value);
                    }
                }

                return new TelegramServerStatusDto
                {
                    ServerId = server.Id,
                    ServerName = server.ServerName,
                    GameVersion = server.AppVersion,
                    LoaderType = server.LoaderType,
                    IsOnline = isOnline,
                    PlayersOnline = isOnline ? status?.PlayersOnline : null,
                    PlayersMax = isOnline ? status?.PlayersMax : null,
                    LatencyMs = isOnline ? status?.LatencyMs : null,
                    UptimeSeconds = uptimeSeconds,
                    LastCheckedAt = status?.LastCheckedAt
                };
            }).ToList()
        };

        return Ok(response);
    }

    /// <summary>
    /// Returns the effective bot command policy for one Telegram account. Unlinked accounts
    /// and unknown roles fall back to the regular user role.
    /// </summary>
    [HttpGet("commands/access")]
    public async Task<IActionResult> GetCommandAccess(
        [FromQuery] long telegramId,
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

        var policy = _commandPolicy
                     ?? new TelegramBotCommandPolicyService(
                         _context, NullLogger<TelegramBotCommandPolicyService>.Instance);
        return Ok(await policy.ResolveAccessAsync(telegramId, cancellationToken));
    }

    /// <summary>
    /// Stores a group/channel where the bot was added or whose membership status changed.
    /// Called by the Go bot for my_chat_member updates so admins can target announcements.
    /// </summary>
    [HttpPost("chats/sync")]
    public async Task<IActionResult> SyncChat(
        [FromBody] TelegramKnownChatSyncDto request,
        CancellationToken cancellationToken)
    {
        if (_announcements == null)
            return Error(
                StatusCodes.Status503ServiceUnavailable,
                "TELEGRAM_DISABLED",
                "Announcement chats are not configured.");
        try
        {
            return Ok(await _announcements.SyncChatAsync(request, cancellationToken));
        }
        catch (ApplicationOperationException ex)
        {
            return Error(ex.StatusCode, ex.ErrorCode, ex.Message);
        }
    }

    /// <summary>
    /// Public download catalog for the bot. Served from ConfigCacheService so a closed
    /// switch never leaks URLs; returns platform list only when the catalog is enabled.
    /// </summary>
    [HttpGet("downloads")]
    public async Task<IActionResult> GetDownloads(
        [FromQuery] long? telegramId = null,
        CancellationToken cancellationToken = default)
    {
        if (telegramId is <= 0)
        {
            return Error(
                StatusCodes.Status400BadRequest,
                "INVALID_REQUEST",
                "telegramId must be positive.");
        }

        return Ok(await _downloads.GetPublicCatalogAsync(telegramId, cancellationToken));
    }

    [HttpGet("admin/downloads")]
    public async Task<IActionResult> GetAdminDownloads(
        [FromQuery] long actorTelegramId,
        CancellationToken cancellationToken)
    {
        if (actorTelegramId <= 0)
        {
            return Error(
                StatusCodes.Status400BadRequest,
                "INVALID_REQUEST",
                "actorTelegramId must be positive.");
        }

        try
        {
            var actor = await ResolveAdminActorAsync(actorTelegramId, cancellationToken);
            _logger.LogDebug("Telegram admin {Actor} requested client download status.", actor.Username);
            return Ok(await _downloads.GetTelegramAdminStatusAsync(cancellationToken));
        }
        catch (TelegramAdminException ex)
        {
            return Error(ex.StatusCode, ex.ErrorCode, ex.Message);
        }
    }

    [HttpPost("admin/downloads/toggle")]
    public async Task<IActionResult> ToggleDownloads(
        [FromBody] TelegramAdminDownloadsToggleRequestDto request,
        CancellationToken cancellationToken)
    {
        if (request == null || request.ActorTelegramId <= 0)
        {
            return Error(
                StatusCodes.Status400BadRequest,
                "INVALID_REQUEST",
                "actorTelegramId must be positive.");
        }

        try
        {
            var actor = await ResolveAdminActorAsync(request.ActorTelegramId, cancellationToken);
            var settings = await _downloads.UpdateSettingsAsync(
                request.Enabled,
                request.DisabledMessage,
                actor.Username,
                viaTelegram: true,
                ct: cancellationToken);

            _logger.LogInformation(
                "Telegram admin {Actor} changed client downloads (enabled={Enabled}).",
                actor.Username,
                settings.Enabled);

            return Ok(settings);
        }
        catch (TelegramAdminException ex)
        {
            return Error(ex.StatusCode, ex.ErrorCode, ex.Message);
        }
        catch (ClientDownloadException ex)
        {
            return Error(ex.StatusCode, ex.ErrorCode, ex.Message);
        }
    }

    /// <summary>
    /// Resolves the linked account behind actorTelegramId using the shared admin access service.
    /// </summary>
    private async Task<TelegramAdminActor> ResolveAdminActorAsync(
        long actorTelegramId,
        CancellationToken cancellationToken)
    {
        if (_adminAccess != null)
        {
            return await _adminAccess.ResolveAsync(
                actorTelegramId,
                requireAdminRole: true,
                cancellationToken: cancellationToken);
        }

        // Compatibility path for tests constructing the controller without DI.
        var user = await _context.McAuthAccounts
            .AsNoTracking()
            .Where(u => u.TelegramId == actorTelegramId)
            .Select(u => new { u.Id, u.Username })
            .FirstOrDefaultAsync(cancellationToken);

        if (user == null)
        {
            throw new TelegramAdminException(
                StatusCodes.Status404NotFound,
                "USER_NOT_FOUND",
                "No user is linked to this Telegram account.");
        }

        var snapshot = await _access.GetSnapshotAsync(user.Id, cancellationToken);
        if (!snapshot.Exists)
        {
            throw new TelegramAdminException(
                StatusCodes.Status404NotFound,
                "USER_NOT_FOUND",
                "The linked account no longer exists.");
        }

        if (snapshot.Ban.IsBanned)
        {
            throw new TelegramAdminException(
                StatusCodes.Status403Forbidden,
                "ACCOUNT_BANNED",
                "This account is banned.");
        }

        if (!string.Equals(snapshot.Role, Roles.Admin, StringComparison.OrdinalIgnoreCase))
        {
            throw new TelegramAdminException(
                StatusCodes.Status403Forbidden,
                "FORBIDDEN",
                "Administrator role is required.");
        }

        return new TelegramAdminActor(
            user.Id,
            user.Username,
            string.Empty,
            snapshot.Role ?? Roles.Admin,
            new HashSet<string>(StringComparer.Ordinal));
    }

    private IActionResult Error(int status, string code, string message) =>
        StatusCode(status, new
        {
            status,
            error = code,
            message
        });
}
