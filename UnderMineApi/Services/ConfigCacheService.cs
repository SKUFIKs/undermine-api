using UnderMineApi.Models;
using UnderMineApi.Data;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using StackExchange.Redis;

namespace UnderMineApi.Services
{
    public class ConfigCacheService
    {
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<ConfigCacheService> _logger;
        private readonly IConnectionMultiplexer? _redis;
        private const string CacheKey = "ConfigCache:Servers";

        public virtual List<ServerManifest> CachedServers { get; set; } = new();
        public virtual bool SupportEnabled { get; set; } = true;
        public virtual bool SupportAllowDuringMaintenance { get; set; } = true;
        public virtual bool IsApiLocked { get; set; }
        public virtual bool ClientDownloadsEnabled { get; set; }
        public virtual bool CleanBuildDownloadsEnabled { get; set; } = true;
        public virtual string ClientDownloadsDisabledMessage { get; set; } =
            ClientDownloadDefaults.DefaultDisabledMessage;
        public virtual List<ClientDownloadArtifact> CachedDownloadArtifacts { get; set; } = new();
        public virtual bool AccessGateEnabled { get; set; }
        public virtual bool AccessGateProtectDownloads { get; set; } = true;
        public virtual bool AccessGateProtectCleanArchives { get; set; } = true;
        public virtual string AccessGateMessage { get; set; } = AccessGateDefaults.DefaultMessage;
        public virtual List<string> DefaultUserPermissions { get; set; } = UserPermissions.All.ToList();
        public virtual string TimeZoneId { get; set; } = TimeZoneDefaults.DefaultTimeZoneId;
        public ConfigCacheService(IServiceScopeFactory scopeFactory, ILogger<ConfigCacheService> logger, IConnectionMultiplexer? redis = null)
        {
            _scopeFactory = scopeFactory;
            _logger = logger;
            _redis = redis;
        }

        public virtual bool IsMaintenance { get; set; }

        public async Task RefreshCacheAsync(CancellationToken ct = default)
        {
            try
            {
                using (var scope = _scopeFactory.CreateScope())
                {
                    var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();

                    CachedServers = await dbContext.ServerManifests
                        .AsNoTracking()
                        .Include(s => s.Config)
                        .Where(s => s.IsActive)
                        .ToListAsync(ct);

                    var settings = await dbContext.GlobalSettings.AsNoTracking().ToListAsync(ct);

                    var maintenanceValue = settings.FirstOrDefault(s => s.Key == "Maintenance")?.Value == "true";
                    SupportEnabled = ReadSettingBool(settings, "SupportEnabled", defaultValue: true);
                    SupportAllowDuringMaintenance = ReadSettingBool(
                        settings, "SupportAllowDuringMaintenance", defaultValue: true);

                    ClientDownloadsEnabled = string.Equals(
                        settings.FirstOrDefault(s => s.Key == ClientDownloadDefaults.EnabledSettingKey)?.Value,
                        "true",
                        StringComparison.OrdinalIgnoreCase);
                    CleanBuildDownloadsEnabled = ReadSettingBool(
                        settings,
                        ClientDownloadDefaults.CleanBuildDownloadsEnabledSettingKey,
                        defaultValue: true);
                    ClientDownloadsDisabledMessage =
                        settings.FirstOrDefault(s => s.Key == ClientDownloadDefaults.DisabledMessageSettingKey)?.Value
                        ?? ClientDownloadDefaults.DefaultDisabledMessage;
                    AccessGateEnabled = ReadSettingBool(
                        settings, AccessGateDefaults.EnabledSettingKey, defaultValue: false);
                    AccessGateProtectDownloads = ReadSettingBool(
                        settings, AccessGateDefaults.ProtectDownloadsSettingKey, defaultValue: true);
                    AccessGateProtectCleanArchives = ReadSettingBool(
                        settings, AccessGateDefaults.ProtectCleanArchivesSettingKey, defaultValue: true);
                    AccessGateMessage =
                        settings.FirstOrDefault(s => s.Key == AccessGateDefaults.MessageSettingKey)?.Value
                        ?? AccessGateDefaults.DefaultMessage;
                    DefaultUserPermissions = UserPermissions.ParseStored(
                        settings.FirstOrDefault(s => s.Key == AccessGateDefaults.DefaultPermissionsSettingKey)?.Value,
                        nullMeansAll: true);
                    TimeZoneId = TimeZoneResolver.NormalizeOrDefault(
                        settings.FirstOrDefault(s => s.Key == TimeZoneDefaults.SettingKey)?.Value);
                    CachedDownloadArtifacts = await dbContext.ClientDownloadArtifacts
                        .AsNoTracking()
                        .OrderBy(a => a.SortOrder)
                        .ThenBy(a => a.Id)
                        .ToListAsync(ct);

                    // ApiLockMiddleware reads these flags, so they must be refreshed together with
                    // the server list - otherwise switching maintenance mode in the admin panel has
                    // no effect until the application restarts.
                    IsMaintenance = maintenanceValue;
                    IsApiLocked = maintenanceValue;

                    _logger.LogDebug(
                        "Config cache refreshed. Servers: {ServersCount}, Maintenance: {IsMaintenance}, Downloads: {DownloadsEnabled} ({DownloadArtifactsCount} artifacts), AccessGate: {AccessGateEnabled}",
                        CachedServers.Count,
                        maintenanceValue,
                        ClientDownloadsEnabled,
                        CachedDownloadArtifacts.Count,
                        AccessGateEnabled);

                    // Update Redis cache (for other instances)
                    if (_redis != null)
                    {
                        try
                        {
                            var json = JsonSerializer.Serialize(CachedServers);
                            var db = _redis.GetDatabase();
                            await db.StringSetAsync(CacheKey, json, expiry: TimeSpan.FromMinutes(10));
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Failed to write cache to Redis");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to refresh config cache");
            }
        }

        private static bool ReadSettingBool(
            List<GlobalSetting> settings,
            string key,
            bool defaultValue)
        {
            var raw = settings.FirstOrDefault(s => s.Key == key)?.Value;
            return bool.TryParse(raw, out var parsed) ? parsed : defaultValue;
        }

        /// <summary>
        /// Reloads the local snapshot immediately and notifies other API replicas through Redis
        /// (when Redis is configured). Used after any download catalog mutation.
        /// </summary>
        public async Task RefreshAndNotifyAsync(CancellationToken ct = default)
        {
            await RefreshCacheAsync(ct);

            if (_redis == null)
                return;

            try
            {
                var subscriber = _redis.GetSubscriber();
                await subscriber.PublishAsync(
                    RedisChannel.Literal("ConfigCache:Updated"),
                    DateTimeOffset.UtcNow.ToString("o"));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to publish config cache update");
            }
        }

        // Try to load cache from Redis on startup
        public async Task TryLoadFromDistributedCacheAsync(CancellationToken ct = default)
        {
            if (_redis == null) return;

            try
            {
                var db = _redis.GetDatabase();
                var str = await db.StringGetAsync(CacheKey);
                if (!str.IsNullOrEmpty)
                {
                    var list = JsonSerializer.Deserialize<List<ServerManifest>>(str!);
                    if (list != null)
                    {
                        CachedServers = list;
                        _logger.LogInformation(
                            "Cache loaded from Redis. Servers: {ServersCount}",
                            CachedServers.Count);
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to load cache from Redis");
            }
        }
    }
}
