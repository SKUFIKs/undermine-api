using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using UnderMineApi.Data;
using UnderMineApi.DTOs;
using UnderMineApi.Models;
using UnderMineApi.Services.Interfaces;
using UnderMineApi.Services.Security;

namespace UnderMineApi.Services.Telegram;

public sealed record TelegramBotCommandDescriptor(
    string Key,
    string Command,
    string Label,
    string Description);

/// <summary>
/// Stores per-role bot command availability in global_settings. Disabled command keys are
/// persisted as a small JSON map; missing settings mean every command is enabled.
/// </summary>
public sealed class TelegramBotCommandPolicyService
{
    public const string SettingKey = "TelegramBotCommandAccess";

    public static readonly IReadOnlyList<TelegramBotCommandDescriptor> Commands = new[]
    {
        new TelegramBotCommandDescriptor(
            "start", "/start", "Start / linking",
            "Start the bot and confirm a launcher deep link."),
        new TelegramBotCommandDescriptor(
            "download", "/download", "Download client",
            "Open the launcher download catalog."),
        new TelegramBotCommandDescriptor(
            "apply", "/apply", "Apply for access",
            "Submit an application to an open recruitment campaign."),
        new TelegramBotCommandDescriptor(
            "survey", "/survey", "Surveys",
            "Open and complete an available quality survey."),
        new TelegramBotCommandDescriptor(
            "servers", "/servers", "Servers status",
            "Show active game servers and their online status (works in groups)."),
        new TelegramBotCommandDescriptor(
            "profile", "/profile", "Player profile",
            "Show the linked player profile and statistics."),
        new TelegramBotCommandDescriptor(
            "settings", "/settings", "Notification settings",
            "Manage Telegram notification preferences."),
        new TelegramBotCommandDescriptor(
            "support", "/support", "Support",
            "Create and continue a support request."),
        new TelegramBotCommandDescriptor(
            "unlink", "/unlink", "Unlink Telegram",
            "Unlink the current Telegram account."),
        new TelegramBotCommandDescriptor(
            "help", "/help", "Help",
            "Show the bot command reference."),
        new TelegramBotCommandDescriptor(
            "admin", "/admin", "Admin panel",
            "Open the bot admin panel. API permissions still apply."),
        new TelegramBotCommandDescriptor(
            "user", "/user", "User search",
            "Search players and manage bans. API permissions still apply."),
        new TelegramBotCommandDescriptor(
            "reports", "/reports", "Crash reports",
            "Review player crash reports. API permissions still apply."),
        new TelegramBotCommandDescriptor(
            "chat", "/chat", "Game chat",
            "Read in-game chat messages. API permissions still apply."),
        new TelegramBotCommandDescriptor(
            "maintenance", "/maintenance", "Maintenance mode",
            "Toggle maintenance mode. Requires administrator access.")
    };

    private static readonly string[] RoleOrder = { Roles.User, Roles.Moderator, Roles.Admin };

    private static readonly IReadOnlyDictionary<string, string> RoleLabels =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [Roles.User] = "User",
            [Roles.Moderator] = "Moderator",
            [Roles.Admin] = "Admin"
        };

    private static readonly IReadOnlySet<string> KnownCommands =
        Commands.Select(command => command.Key).ToHashSet(StringComparer.Ordinal);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly AppDbContext _context;
    private readonly ILogger<TelegramBotCommandPolicyService> _logger;
    private readonly IAccessGateService? _accessGate;

    public TelegramBotCommandPolicyService(
        AppDbContext context,
        ILogger<TelegramBotCommandPolicyService> logger,
        IAccessGateService? accessGate = null)
    {
        _context = context;
        _logger = logger;
        _accessGate = accessGate;
    }

    public async Task<TelegramBotCommandSettingsDto> GetSettingsAsync(
        CancellationToken cancellationToken = default)
    {
        var policy = await LoadPolicyAsync(cancellationToken);

        return new TelegramBotCommandSettingsDto
        {
            Commands = Commands.Select(command => new TelegramBotCommandDto
            {
                Key = command.Key,
                Command = command.Command,
                Label = command.Label,
                Description = command.Description
            }).ToList(),
            Roles = RoleOrder.Select(role => new TelegramBotCommandRoleDto
            {
                Role = role,
                Label = RoleLabels[role],
                DisabledCommands = policy[role].OrderBy(key => key, StringComparer.Ordinal).ToList()
            }).ToList()
        };
    }

    public async Task<TelegramBotCommandAccessDto> ResolveAccessAsync(
        long telegramId,
        CancellationToken cancellationToken = default)
    {
        var storedRole = await _context.McAuthAccounts
            .AsNoTracking()
            .Where(account => account.TelegramId == telegramId)
            .Select(account => account.Role)
            .FirstOrDefaultAsync(cancellationToken);

        var role = NormalizeRole(storedRole) ?? Roles.User;
        var policy = await LoadPolicyAsync(cancellationToken);
        var disabled = new HashSet<string>(policy[role], StringComparer.Ordinal);
        if (_accessGate is { IsEnabled: true })
        {
            var permissions = await _accessGate.GetEffectivePermissionsAsync(
                null,
                telegramId,
                cancellationToken);
            foreach (var requirement in UserPermissions.BotCommandRequirements)
            {
                if (requirement.Value.Any(permission => !permissions.Contains(permission)))
                    disabled.Add(requirement.Key);
            }
        }

        return new TelegramBotCommandAccessDto
        {
            Role = role,
            DisabledCommands = disabled.OrderBy(key => key, StringComparer.Ordinal).ToList()
        };
    }

    public async Task<(bool Success, string Error, string Role, string[] DisabledCommands)> UpdateRoleAsync(
        string role,
        IEnumerable<string>? disabledCommands,
        CancellationToken cancellationToken = default)
    {
        var normalizedRole = NormalizeRole(role);
        if (normalizedRole == null)
            return (false, "INVALID_ROLE", string.Empty, Array.Empty<string>());

        var disabled = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in disabledCommands ?? Array.Empty<string>())
        {
            var key = raw?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(key)) continue;
            if (!KnownCommands.Contains(key))
                return (false, "INVALID_COMMAND", normalizedRole, Array.Empty<string>());
            disabled.Add(key);
        }

        var policy = await LoadPolicyAsync(cancellationToken);
        policy[normalizedRole] = disabled;
        await SavePolicyAsync(policy, cancellationToken);

        return (
            true,
            string.Empty,
            normalizedRole,
            disabled.OrderBy(key => key, StringComparer.Ordinal).ToArray());
    }

    private async Task<Dictionary<string, HashSet<string>>> LoadPolicyAsync(
        CancellationToken cancellationToken)
    {
        var policy = CreateEmptyPolicy();
        var setting = await _context.GlobalSettings
            .AsNoTracking()
            .FirstOrDefaultAsync(item => item.Key == SettingKey, cancellationToken);

        if (setting == null || string.IsNullOrWhiteSpace(setting.Value))
            return policy;

        try
        {
            var parsed = JsonSerializer.Deserialize<Dictionary<string, List<string>?>>(
                setting.Value, JsonOptions);
            if (parsed == null) return policy;

            foreach (var pair in parsed)
            {
                var role = NormalizeRole(pair.Key);
                if (role == null || pair.Value == null) continue;

                foreach (var raw in pair.Value)
                {
                    var key = raw?.Trim().ToLowerInvariant();
                    if (!string.IsNullOrEmpty(key) && KnownCommands.Contains(key))
                        policy[role].Add(key);
                }
            }
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Invalid Telegram bot command access setting; using defaults");
        }

        return policy;
    }

    private async Task SavePolicyAsync(
        Dictionary<string, HashSet<string>> policy,
        CancellationToken cancellationToken)
    {
        var payload = RoleOrder.ToDictionary(
            role => role,
            role => policy[role].OrderBy(key => key, StringComparer.Ordinal).ToArray());
        var value = JsonSerializer.Serialize(payload, JsonOptions);

        var setting = await _context.GlobalSettings
            .FirstOrDefaultAsync(item => item.Key == SettingKey, cancellationToken);
        if (setting == null)
        {
            _context.GlobalSettings.Add(new GlobalSetting
            {
                Key = SettingKey,
                Value = value
            });
        }
        else
        {
            setting.Value = value;
        }

        await _context.SaveChangesAsync(cancellationToken);
    }

    private static Dictionary<string, HashSet<string>> CreateEmptyPolicy()
    {
        var policy = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var role in RoleOrder)
            policy[role] = new HashSet<string>(StringComparer.Ordinal);
        return policy;
    }

    private static string? NormalizeRole(string? role)
    {
        var value = role?.Trim().ToLowerInvariant();
        return value is Roles.User or Roles.Moderator or Roles.Admin ? value : null;
    }
}
