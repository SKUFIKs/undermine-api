using Microsoft.EntityFrameworkCore;
using UnderMineApi.Data;
using UnderMineApi.DTOs;
using UnderMineApi.Models;

namespace UnderMineApi.Services;

public sealed class TimeZoneSettingsService
{
    private readonly AppDbContext _context;
    private readonly ConfigCacheService _cache;
    private readonly AdminAuditService _audit;
    private readonly ILogger<TimeZoneSettingsService> _logger;

    public TimeZoneSettingsService(
        AppDbContext context,
        ConfigCacheService cache,
        AdminAuditService audit,
        ILogger<TimeZoneSettingsService> logger)
    {
        _context = context;
        _cache = cache;
        _audit = audit;
        _logger = logger;
    }

    public async Task<TimeZoneSettingsDto> GetAsync(CancellationToken cancellationToken = default)
    {
        var value = await _context.GlobalSettings
            .AsNoTracking()
            .Where(s => s.Key == TimeZoneDefaults.SettingKey)
            .Select(s => s.Value)
            .FirstOrDefaultAsync(cancellationToken);
        return BuildDto(TimeZoneResolver.NormalizeOrDefault(value));
    }

    public async Task<TimeZoneSettingsDto> UpdateAsync(
        string? timeZone,
        string actor,
        CancellationToken cancellationToken = default)
    {
        if (!TimeZoneResolver.TryNormalize(timeZone, out var normalized, out var error))
        {
            throw new TimeZoneSettingsException(
                "INVALID_TIME_ZONE",
                error ?? "Unknown time zone.");
        }

        var setting = await _context.GlobalSettings
            .FirstOrDefaultAsync(s => s.Key == TimeZoneDefaults.SettingKey, cancellationToken);
        if (setting == null)
        {
            _context.GlobalSettings.Add(new GlobalSetting
            {
                Key = TimeZoneDefaults.SettingKey,
                Value = normalized
            });
        }
        else
        {
            setting.Value = normalized;
        }

        await _context.SaveChangesAsync(cancellationToken);
        await _audit.LogAsync(
            NormalizeActor(actor),
            "update_time_zone",
            "global_settings",
            null,
            $"timeZone={normalized}",
            cancellationToken);
        await _cache.RefreshAndNotifyAsync(cancellationToken);

        _logger.LogInformation(
            "Time zone updated to {TimeZone}.",
            normalized);
        return BuildDto(normalized);
    }

    private static TimeZoneSettingsDto BuildDto(string timeZone) => new()
    {
        TimeZone = timeZone,
        DefaultTimeZone = TimeZoneDefaults.DefaultTimeZoneId,
        Options = TimeZoneResolver.BuildOptions(timeZone)
            .Select(option => new TimeZoneOptionDto { Id = option.Id, Label = option.Label })
            .ToList()
    };

    private static string NormalizeActor(string? actor)
    {
        var cleaned = LogSanitizer.Clean(actor).Trim();
        return cleaned.Length == 0
            ? "system"
            : cleaned.Length <= 100 ? cleaned : cleaned[..100];
    }
}

public sealed class TimeZoneSettingsException : Exception
{
    public string ErrorCode { get; }

    public TimeZoneSettingsException(string errorCode, string message) : base(message)
    {
        ErrorCode = errorCode;
    }
}
