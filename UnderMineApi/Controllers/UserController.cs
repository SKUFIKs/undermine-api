using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using UnderMineApi.Data;
using UnderMineApi.DTOs;
using UnderMineApi.Extensions;
using UnderMineApi.Services;
using UnderMineApi.Services.Interfaces;
using UnderMineApi.Services.Registration;
using UnderMineApi.Services.Telegram;

namespace UnderMineApi.Controllers
{

    [ApiController]
    [Route("api/v1.0")]
    [Authorize]
    public class UserController : ControllerBase
    {
        private readonly AppDbContext _context;
        private readonly ILogger<UserController> _logger;
        private readonly IUserService _userService;
        private readonly ITelegramVerificationService _telegram;
        private readonly PlayerStatsService _playerStats;

        public UserController(
            AppDbContext context,
            ILogger<UserController> logger,
            IUserService userService,
            ITelegramVerificationService telegram,
            PlayerStatsService playerStats)
        {
            _context = context;
            _logger = logger;
            _userService = userService;
            _telegram = telegram;
            _playerStats = playerStats;
        }

        private string? GetUsername() => User.FindFirstValue(ClaimTypes.Name);

        [HttpGet("user_data")]
        public async Task<IActionResult> GetUserData()
        {
            var requestId = HttpContext.Items.ContainsKey("RequestId") ? HttpContext.Items["RequestId"]?.ToString() : null;
            using (_logger.BeginScope(new Dictionary<string, object?> { ["RequestId"] = requestId }))
            {
                try
                {
                    var username = GetUsername();
                    if (string.IsNullOrEmpty(username))
                    {
                        _logger.LogWarning("GetUserData failed: user not authenticated");
                        return Unauthorized();
                    }

                    _logger.LogInformation("Fetching user data for {Username}", LogSanitizer.Clean(username));

                    var dbUser = await _context.McAuthAccounts
                        .Include(u => u.Stats)
                        .FirstOrDefaultAsync(u => u.Username == username);

                    if (dbUser == null)
                    {
                        _logger.LogWarning("GetUserData failed: user {Username} not found", LogSanitizer.Clean(username));
                        return NotFound(new { Error = "USER_NOT_FOUND" });
                    }

                    // Bans are enforced earlier by AccountBanMiddleware, so a banned account can
                    // never reach this action.
                    var response = new
                    {
                        dbUser.Username,
                        dbUser.RealName,
                        dbUser.Uuid,
                        TelegramLinked = dbUser.TelegramId != null
                    };

                    _logger.LogInformation(
                        "Returned user data for {Username} (ID: {UserId})",
                        LogSanitizer.Clean(username), dbUser.Id);

                    return Ok(response);
                }
                catch (Exception ex)
                {
                    _logger.LogError(
                        ex,
                        "Error retrieving user data for {Username}: {ErrorMessage}",
                        LogSanitizer.Clean(GetUsername()),
                        LogSanitizer.Clean(ex.Message));
                    return StatusCode(500, new { Error = "INTERNAL_ERROR" });
                }
            }
        }

        [HttpPost("user/telegram/link-start")]
        [EnableRateLimiting(RateLimitingExtensions.ApiPolicy)]
        public async Task<IActionResult> StartTelegramLink(CancellationToken cancellationToken)
        {
            var requestId = HttpContext.Items.ContainsKey("RequestId") ? HttpContext.Items["RequestId"]?.ToString() : null;
            using (_logger.BeginScope(new Dictionary<string, object?> { ["RequestId"] = requestId }))
            {
                if (!long.TryParse(User.FindFirst("UserId")?.Value, out var userId))
                {
                    return Unauthorized(new
                    {
                        status = 401,
                        error = "INVALID_TOKEN",
                        message = "Token does not contain a user id."
                    });
                }

                try
                {
                    var ip = RegistrationIp.Normalize(HttpContext.Connection.RemoteIpAddress)?.ToString()
                             ?? string.Empty;

                    var result = await _telegram.StartLinkAsync(userId, ip, cancellationToken);

                    if (!result.Success)
                    {
                        if (result.RetryAfterSeconds is > 0)
                            Response.Headers.RetryAfter = result.RetryAfterSeconds.Value.ToString();

                        var status = result.Error switch
                        {
                            "USER_NOT_FOUND" => StatusCodes.Status404NotFound,
                            "ACCOUNT_ALREADY_LINKED" => StatusCodes.Status409Conflict,
                            "RESEND_COOLDOWN" => StatusCodes.Status429TooManyRequests,
                            "TELEGRAM_BOT_DISABLED" => StatusCodes.Status503ServiceUnavailable,
                            _ => StatusCodes.Status500InternalServerError
                        };

                        return StatusCode(status, new
                        {
                            status,
                            error = result.Error ?? "INTERNAL_ERROR",
                            message = result.Message ?? "Could not start Telegram linking.",
                            retry_after = result.RetryAfterSeconds
                        });
                    }

                    var challenge = result.Challenge!;
                    return Ok(new TelegramChallengeResponseDto
                    {
                        ChallengeId = challenge.ChallengeId,
                        BotLink = challenge.BotLink,
                        ExpiresAt = challenge.ExpiresAt
                    });
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Telegram link-start failed for user {UserId}: {ErrorMessage}",
                        userId, ex.Message);
                    return StatusCode(500, new
                    {
                        status = 500,
                        error = "INTERNAL_ERROR",
                        message = "Server unavailable"
                    });
                }
            }
        }

        [HttpGet("user_data/statistics")]
        public async Task<IActionResult> GetUserStatistics()
        {
            var requestId = HttpContext.Items.ContainsKey("RequestId") ? HttpContext.Items["RequestId"]?.ToString() : null;
            using (_logger.BeginScope(new Dictionary<string, object?> { ["RequestId"] = requestId }))
            {
                try
                {
                    var username = GetUsername();
                    if (string.IsNullOrEmpty(username))
                    {
                        _logger.LogWarning("GetUserStatistics failed: user not authenticated");
                        return Unauthorized();
                    }

                    _logger.LogInformation("Fetching user statistics for {Username}", LogSanitizer.Clean(username));

                    var dbUser = await _context.McAuthAccounts
                        .Include(u => u.Stats)
                        .FirstOrDefaultAsync(u => u.Username == username);

                    if (dbUser == null)
                    {
                        _logger.LogWarning(
                            "GetUserStatistics failed: user {Username} not found",
                            LogSanitizer.Clean(username));
                        return NotFound(new { Error = "USER_NOT_FOUND" });
                    }

                    // Bans are enforced earlier by AccountBanMiddleware, so a banned account can
                    // never reach this action.
                    var serverStats = await _playerStats.GetProfileAsync(
                        dbUser.Uuid,
                        HttpContext?.RequestAborted ?? CancellationToken.None);

                    var legacyPlayTime = dbUser.Stats?.PlayTime ?? 0;
                    var legacyMurders = dbUser.Stats?.Murders ?? 0;
                    var legacyDeaths = dbUser.Stats?.Deaths ?? 0;

                    var statistics = new UserProfileStatisticsDto
                    {
                        PlayTime = serverStats.HasServerStats
                            ? serverStats.PlayTimeSeconds / 60
                            : legacyPlayTime,
                        Murders = serverStats.HasServerStats
                            ? serverStats.MobKills + serverStats.PlayerKills
                            : legacyMurders,
                        Deaths = serverStats.HasServerStats
                            ? serverStats.Deaths
                            : legacyDeaths,
                        PlayTimeSeconds = serverStats.PlayTimeSeconds,
                        DistanceMeters = serverStats.DistanceMeters,
                        MobKills = serverStats.MobKills,
                        PlayerKills = serverStats.PlayerKills,
                        DamageDealt = serverStats.DamageDealt,
                        DamageTaken = serverStats.DamageTaken,
                        HasServerStats = serverStats.HasServerStats,
                        UpdatedAt = serverStats.UpdatedAt
                    };

                    var response = new
                    {
                        dbUser.RealName,
                        dbUser.Uuid,
                        dbUser.Role,
                        Statistics = statistics
                    };

                    _logger.LogInformation(
                        "Returned user statistics for {Username} (ID: {UserId})",
                        LogSanitizer.Clean(username), dbUser.Id);

                    return Ok(response);
                }
                catch (Exception ex)
                {
                    _logger.LogError(
                        ex,
                        "Error retrieving user statistics for {Username}: {ErrorMessage}",
                        LogSanitizer.Clean(GetUsername()),
                        LogSanitizer.Clean(ex.Message));
                    return StatusCode(500, new { Error = "INTERNAL_ERROR" });
                }
            }
        }

        [HttpPatch("user/password")]
        public async Task<IActionResult> ChangePassword(
            [FromBody] ChangePasswordRequestDto request,
            CancellationToken cancellationToken)
        {
            var requestId = HttpContext.Items.ContainsKey("RequestId") ? HttpContext.Items["RequestId"]?.ToString() : null;
            using (_logger.BeginScope(new Dictionary<string, object?> { ["RequestId"] = requestId }))
            {
                if (!ModelState.IsValid)
                {
                    return BadRequest(new
                    {
                        status = 400,
                        error = "INVALID_REQUEST",
                        message = "Current and new password are required."
                    });
                }

                var userIdValue = User.FindFirst("UserId")?.Value;
                if (!long.TryParse(userIdValue, out var userId))
                {
                    return Unauthorized(new
                    {
                        status = 401,
                        error = "INVALID_TOKEN",
                        message = "Token does not contain a user id."
                    });
                }

                var result = await _userService.ChangeOwnPasswordAsync(
                    userId, request.CurrentPassword, request.NewPassword, cancellationToken);

                if (!result.Success)
                {
                    _logger.LogWarning(
                        "Password change failed for user {UserId}: {Error}", userId, result.Error);

                    return result.Error switch
                    {
                        "USER_NOT_FOUND" => NotFound(new { error = result.Error, message = result.Message }),
                        "INVALID_CURRENT_PASSWORD" => Unauthorized(new
                        {
                            status = 401,
                            error = result.Error,
                            message = result.Message
                        }),
                        "WEAK_PASSWORD" or "SAME_PASSWORD" => BadRequest(new
                        {
                            status = 400,
                            error = result.Error,
                            message = result.Message
                        }),
                        _ => StatusCode(500, new { error = "INTERNAL_ERROR" })
                    };
                }

                _logger.LogInformation("Password changed for user {UserId}", userId);

                return Ok(new
                {
                    success = true,
                    message = "Password changed successfully.",
                    token = result.Token,
                    expiresIn = result.ExpiresIn
                });
            }
        }

        [HttpGet("{id}/public-key")]
        public async Task<IActionResult> GetPublicKey(long id)
        {
            var requestId = HttpContext.Items.ContainsKey("RequestId") ? HttpContext.Items["RequestId"]?.ToString() : null;
            using (_logger.BeginScope(new Dictionary<string, object?> { ["RequestId"] = requestId }))
            {
                _logger.LogInformation("Fetching public key for user ID {UserId}", id);

                var user = await _context.McAuthAccounts
                    .Where(u => u.Id == id)
                    .Select(u => new { u.PublicKey })
                    .FirstOrDefaultAsync();

                if (user == null)
                {
                    _logger.LogWarning("GetPublicKey failed: user ID {UserId} not found", id);
                    return NotFound(new { error = "USER_NOT_FOUND" });
                }

                if (string.IsNullOrEmpty(user.PublicKey))
                {
                    _logger.LogWarning("GetPublicKey failed: user ID {UserId} has no public key set", id);
                    return BadRequest(new { error = "KEY_NOT_SET" });
                }

                _logger.LogInformation("Returned public key for user ID {UserId}", id);

                return Ok(new { publicKey = user.PublicKey });
            }
        }

    }
}
