using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using UnderMineApi.Data;
using UnderMineApi.DTOs;
using UnderMineApi.Models;

namespace UnderMineApi.Services;

/// <summary>
/// Resolves admin-managed join captcha settings from global_settings and falls back to the
/// CAPTCHA_* Vault environment values until the first admin save.
/// </summary>
public sealed class CaptchaSettingsService
{
    private static readonly string[] SettingKeys =
    {
        CaptchaSettingsDefaults.EnabledSettingKey,
        CaptchaSettingsDefaults.ProtectedChatIdsSettingKey,
        CaptchaSettingsDefaults.TimeoutSecondsSettingKey,
        CaptchaSettingsDefaults.MaxAttemptsSettingKey,
        CaptchaSettingsDefaults.OptionsCountSettingKey
    };

    private readonly AppDbContext _context;
    private readonly IConfiguration _configuration;
    private readonly AdminAuditService _audit;
    private readonly ILogger<CaptchaSettingsService> _logger;

    public CaptchaSettingsService(
        AppDbContext context,
        IConfiguration configuration,
        AdminAuditService audit,
        ILogger<CaptchaSettingsService> logger)
    {
        _context = context;
        _configuration = configuration;
        _audit = audit;
        _logger = logger;
    }

    public async Task<CaptchaSettingsDto> GetAsync(CancellationToken cancellationToken = default)
    {
        var stored = await _context.GlobalSettings
            .AsNoTracking()
            .Where(setting => SettingKeys.Contains(setting.Key))
            .ToDictionaryAsync(setting => setting.Key, setting => setting.Value, cancellationToken);
        return Resolve(stored);
    }

    public async Task<CaptchaSettingsDto> UpdateAsync(
        CaptchaSettingsUpdateDto? request,
        string actor,
        CancellationToken cancellationToken = default)
    {
        if (request == null)
        {
            throw new CaptchaSettingsException(
                "INVALID_REQUEST",
                "Request body is required.");
        }

        if (request.TimeoutSec < CaptchaSettingsDefaults.MinTimeoutSeconds ||
            request.TimeoutSec > CaptchaSettingsDefaults.MaxTimeoutSeconds)
        {
            throw new CaptchaSettingsException(
                "INVALID_TIMEOUT",
                $"timeoutSec must be between {CaptchaSettingsDefaults.MinTimeoutSeconds} and {CaptchaSettingsDefaults.MaxTimeoutSeconds}.");
        }
        if (request.MaxAttempts < CaptchaSettingsDefaults.MinMaxAttempts ||
            request.MaxAttempts > CaptchaSettingsDefaults.MaxMaxAttempts)
        {
            throw new CaptchaSettingsException(
                "INVALID_MAX_ATTEMPTS",
                $"maxAttempts must be between {CaptchaSettingsDefaults.MinMaxAttempts} and {CaptchaSettingsDefaults.MaxMaxAttempts}.");
        }
        if (request.OptionsCount < CaptchaSettingsDefaults.MinOptionsCount ||
            request.OptionsCount > CaptchaSettingsDefaults.MaxOptionsCount)
        {
            throw new CaptchaSettingsException(
                "INVALID_OPTIONS_COUNT",
                $"optionsCount must be between {CaptchaSettingsDefaults.MinOptionsCount} and {CaptchaSettingsDefaults.MaxOptionsCount}.");
        }

        var chatIds = new List<long>();
        var seen = new HashSet<long>();
        foreach (var rawId in request.ProtectedChatIds ?? new List<long>())
        {
            if (rawId == 0)
            {
                throw new CaptchaSettingsException(
                    "INVALID_CHAT_ID",
                    "Protected chat IDs must not contain 0.");
            }
            if (seen.Add(rawId))
            {
                chatIds.Add(rawId);
            }
        }
        if (chatIds.Count > CaptchaSettingsDefaults.MaxProtectedChats)
        {
            throw new CaptchaSettingsException(
                "TOO_MANY_PROTECTED_CHATS",
                $"At most {CaptchaSettingsDefaults.MaxProtectedChats} protected chats are allowed.");
        }
        if (request.Enabled && chatIds.Count == 0)
        {
            throw new CaptchaSettingsException(
                "PROTECTED_CHATS_REQUIRED",
                "Add at least one protected chat ID before enabling captcha.");
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [CaptchaSettingsDefaults.EnabledSettingKey] = request.Enabled ? "true" : "false",
            [CaptchaSettingsDefaults.ProtectedChatIdsSettingKey] = JsonSerializer.Serialize(chatIds),
            [CaptchaSettingsDefaults.TimeoutSecondsSettingKey] = request.TimeoutSec.ToString(),
            [CaptchaSettingsDefaults.MaxAttemptsSettingKey] = request.MaxAttempts.ToString(),
            [CaptchaSettingsDefaults.OptionsCountSettingKey] = request.OptionsCount.ToString()
        };

        var rows = await _context.GlobalSettings
            .Where(setting => SettingKeys.Contains(setting.Key))
            .ToDictionaryAsync(setting => setting.Key, cancellationToken);
        foreach (var pair in values)
        {
            if (rows.TryGetValue(pair.Key, out var row))
            {
                row.Value = pair.Value;
            }
            else
            {
                _context.GlobalSettings.Add(new GlobalSetting
                {
                    Key = pair.Key,
                    Value = pair.Value
                });
            }
        }
        await _context.SaveChangesAsync(cancellationToken);

        var normalizedActor = NormalizeActor(actor);
        await _audit.LogAsync(
            normalizedActor,
            "update_captcha_settings",
            "global_settings",
            null,
            $"enabled={(request.Enabled ? "true" : "false")}; protectedChats={chatIds.Count}; timeoutSec={request.TimeoutSec}; maxAttempts={request.MaxAttempts}; optionsCount={request.OptionsCount}",
            cancellationToken);

        _logger.LogInformation(
            "Captcha settings updated by {Actor} (enabled={Enabled}, protectedChats={ProtectedChats}).",
            normalizedActor,
            request.Enabled,
            chatIds.Count);

        return new CaptchaSettingsDto
        {
            Enabled = request.Enabled,
            ProtectedChatIds = chatIds,
            TimeoutSec = request.TimeoutSec,
            MaxAttempts = request.MaxAttempts,
            OptionsCount = request.OptionsCount
        };
    }

    private CaptchaSettingsDto Resolve(IReadOnlyDictionary<string, string> stored)
    {
        var enabled = TryReadBool(stored, CaptchaSettingsDefaults.EnabledSettingKey)
            ?? ReadConfigurationBool("CAPTCHA_ENABLED", false);

        var chatIds = stored.ContainsKey(CaptchaSettingsDefaults.ProtectedChatIdsSettingKey)
            ? ParseStoredChatIds(stored[CaptchaSettingsDefaults.ProtectedChatIdsSettingKey])
            : ParseConfigurationChatIds(_configuration["CAPTCHA_PROTECTED_CHAT_IDS"]);

        var timeout = TryReadInt(stored, CaptchaSettingsDefaults.TimeoutSecondsSettingKey)
            ?? ReadConfigurationInt("CAPTCHA_TIMEOUT_SEC", CaptchaSettingsDefaults.DefaultTimeoutSeconds);
        timeout = Math.Clamp(timeout, CaptchaSettingsDefaults.MinTimeoutSeconds, CaptchaSettingsDefaults.MaxTimeoutSeconds);

        var maxAttempts = TryReadInt(stored, CaptchaSettingsDefaults.MaxAttemptsSettingKey)
            ?? ReadConfigurationInt("CAPTCHA_MAX_ATTEMPTS", CaptchaSettingsDefaults.DefaultMaxAttempts);
        maxAttempts = Math.Clamp(maxAttempts, CaptchaSettingsDefaults.MinMaxAttempts, CaptchaSettingsDefaults.MaxMaxAttempts);

        var optionsCount = TryReadInt(stored, CaptchaSettingsDefaults.OptionsCountSettingKey)
            ?? ReadConfigurationInt("CAPTCHA_OPTIONS_COUNT", CaptchaSettingsDefaults.DefaultOptionsCount);
        optionsCount = Math.Clamp(optionsCount, CaptchaSettingsDefaults.MinOptionsCount, CaptchaSettingsDefaults.MaxOptionsCount);

        return new CaptchaSettingsDto
        {
            Enabled = enabled,
            ProtectedChatIds = chatIds,
            TimeoutSec = timeout,
            MaxAttempts = maxAttempts,
            OptionsCount = optionsCount
        };
    }

    private bool ReadConfigurationBool(string key, bool fallback) =>
        bool.TryParse(_configuration[key], out var parsed) ? parsed : fallback;

    private int ReadConfigurationInt(string key, int fallback) =>
        int.TryParse(_configuration[key], out var parsed) ? parsed : fallback;

    private static bool? TryReadBool(IReadOnlyDictionary<string, string> stored, string key) =>
        stored.TryGetValue(key, out var raw) && bool.TryParse(raw, out var parsed) ? parsed : null;

    private static int? TryReadInt(IReadOnlyDictionary<string, string> stored, string key) =>
        stored.TryGetValue(key, out var raw) && int.TryParse(raw, out var parsed) ? parsed : null;

    private static List<long> ParseStoredChatIds(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return new List<long>();
        try
        {
            var ids = JsonSerializer.Deserialize<List<long>>(raw) ?? new List<long>();
            return NormalizeChatIds(ids);
        }
        catch (JsonException)
        {
            return new List<long>();
        }
    }

    private static List<long> ParseConfigurationChatIds(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return new List<long>();
        var ids = new List<long>();
        foreach (var part in raw.Split(new[] { ',', ';', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (long.TryParse(part.Trim(), out var parsed))
                ids.Add(parsed);
        }
        return NormalizeChatIds(ids);
    }

    private static List<long> NormalizeChatIds(IEnumerable<long> ids)
    {
        var result = new List<long>();
        var seen = new HashSet<long>();
        foreach (var id in ids)
        {
            if (id != 0 && seen.Add(id))
                result.Add(id);
        }
        return result;
    }

    private static string NormalizeActor(string? actor)
    {
        var cleaned = LogSanitizer.Clean(actor).Trim();
        return cleaned.Length == 0 ? "system" : cleaned.Length <= 100 ? cleaned : cleaned[..100];
    }
}

public sealed class CaptchaSettingsException : Exception
{
    public string ErrorCode { get; }

    public CaptchaSettingsException(string errorCode, string message)
        : base(message)
    {
        ErrorCode = errorCode;
    }
}
