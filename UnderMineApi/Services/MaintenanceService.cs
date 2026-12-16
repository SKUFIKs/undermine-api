using Microsoft.EntityFrameworkCore;
using UnderMineApi.Data;
using UnderMineApi.Models;

namespace UnderMineApi.Services;

/// <summary>
/// Shared maintenance mode switch: updates global_settings, refreshes the local config cache,
/// publishes the Redis invalidation event and writes the admin audit row.
/// </summary>
public sealed class MaintenanceService
{
    private const string MaintenanceKey = "Maintenance";

    private readonly AppDbContext _context;
    private readonly ConfigCacheService _cache;
    private readonly AdminAuditService _audit;
    private readonly ILogger<MaintenanceService> _logger;

    public MaintenanceService(
        AppDbContext context,
        ConfigCacheService cache,
        AdminAuditService audit,
        ILogger<MaintenanceService> logger)
    {
        _context = context;
        _cache = cache;
        _audit = audit;
        _logger = logger;
    }

    public async Task<bool> GetAsync(CancellationToken cancellationToken = default)
    {
        var setting = await _context.GlobalSettings
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Key == MaintenanceKey, cancellationToken);
        return string.Equals(setting?.Value, "true", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<bool> SetAsync(
        bool enabled,
        string actor,
        bool viaTelegram,
        CancellationToken cancellationToken = default)
    {
        var setting = await _context.GlobalSettings
            .FirstOrDefaultAsync(s => s.Key == MaintenanceKey, cancellationToken);

        if (setting == null)
        {
            _context.GlobalSettings.Add(new GlobalSetting
            {
                Key = MaintenanceKey,
                Value = enabled ? "true" : "false"
            });
        }
        else
        {
            setting.Value = enabled ? "true" : "false";
        }

        await _context.SaveChangesAsync(cancellationToken);
        await _cache.RefreshAndNotifyAsync(cancellationToken);

        await _audit.LogAsync(
            actor,
            "set_maintenance",
            "global_settings",
            null,
            $"via={(viaTelegram ? "telegram" : "web")}; enabled={enabled.ToString().ToLowerInvariant()}",
            cancellationToken);

        _logger.LogInformation(
            "Maintenance mode set to {Enabled} by {Actor} via {Source}",
            enabled,
            LogSanitizer.Clean(actor),
            viaTelegram ? "telegram" : "web");

        return enabled;
    }
}
