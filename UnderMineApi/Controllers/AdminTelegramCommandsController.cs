using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using UnderMineApi.DTOs;
using UnderMineApi.Extensions;
using UnderMineApi.Services;
using UnderMineApi.Services.Security;
using UnderMineApi.Services.Telegram;

namespace UnderMineApi.Controllers;

/// <summary>
/// Admin panel editor for per-role Telegram bot command availability. This layer only
/// enables/disables bot commands; API permissions for admin actions remain enforced separately.
/// </summary>
[ApiController]
[Route("api/v1.0/admin/telegram/commands")]
[Authorize(Roles = Roles.Admin)]
[EnableRateLimiting(RateLimitingExtensions.AdminPolicy)]
public class AdminTelegramCommandsController : ControllerBase
{
    private readonly TelegramBotCommandPolicyService _policy;
    private readonly AdminAuditService _audit;
    private readonly ILogger<AdminTelegramCommandsController> _logger;

    public AdminTelegramCommandsController(
        TelegramBotCommandPolicyService policy,
        AdminAuditService audit,
        ILogger<AdminTelegramCommandsController> logger)
    {
        _policy = policy;
        _audit = audit;
        _logger = logger;
    }

    private string Actor =>
        LogSanitizer.Clean(User.Identity?.Name ?? "system");

    [HttpGet]
    public async Task<IActionResult> GetSettings(CancellationToken cancellationToken = default)
    {
        return Ok(await _policy.GetSettingsAsync(cancellationToken));
    }

    [HttpPut("{role}")]
    public async Task<IActionResult> UpdateRole(
        string role,
        [FromBody] TelegramBotCommandRoleUpdateDto request,
        CancellationToken cancellationToken = default)
    {
        if (request == null)
            return BadRequest(new { Error = "INVALID_REQUEST", Message = "A command list is required." });

        var (success, error, normalizedRole, disabledCommands) =
            await _policy.UpdateRoleAsync(role, request.DisabledCommands, cancellationToken);

        if (!success)
        {
            _logger.LogWarning(
                "Admin {Actor} failed to update bot commands for role {Role}: {Error}",
                Actor, LogSanitizer.Clean(role), error);

            return error switch
            {
                "INVALID_ROLE" => BadRequest(new
                {
                    Error = error,
                    Message = "Only the user, moderator and admin roles can be configured."
                }),
                "INVALID_COMMAND" => BadRequest(new
                {
                    Error = error,
                    Message = "The command list contains an unknown bot command."
                }),
                _ => StatusCode(500, new { Error = "INTERNAL_ERROR", Message = "An internal server error occurred." })
            };
        }

        await _audit.LogAsync(
            Actor,
            "update_telegram_command_access",
            "role",
            null,
            $"{normalizedRole}: disabled=[{string.Join(", ", disabledCommands)}]",
            cancellationToken);

        _logger.LogInformation(
            "Admin {Actor} updated Telegram bot commands for role {Role}.",
            Actor, normalizedRole);

        return Ok(new TelegramBotCommandRoleDto
        {
            Role = normalizedRole,
            Label = RoleLabel(normalizedRole),
            DisabledCommands = disabledCommands.ToList()
        });
    }

    private static string RoleLabel(string role) => role switch
    {
        Roles.Moderator => "Moderator",
        Roles.Admin => "Admin",
        _ => "User"
    };
}
