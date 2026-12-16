using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using UnderMineApi.Data;
using UnderMineApi.DTOs;
using UnderMineApi.Models;
using UnderMineApi.Options;
using UnderMineApi.Services.Telegram;

namespace UnderMineApi.Services;

public sealed record ServerPingCycleResult(int Total, int Online, int Failed);

/// <summary>
/// Collects Server List Ping and Prometheus metrics for configured servers, persists the
/// latest state in <c>server_statuses</c> and appends periodic samples to
/// <c>server_metric_samples</c> for charts and aggregate statistics.
/// </summary>
public sealed class ServerStatusService
{
    private readonly AppDbContext _context;
    private readonly IMinecraftServerPingService _ping;
    private readonly IMinecraftMetricsService _metrics;
    private readonly ILogger<ServerStatusService> _logger;
    private readonly IOptions<TelegramBotOptions>? _telegramOptions;
    private readonly ServerAlertState? _alertState;
    private readonly TelegramNotificationService? _notifications;
    private readonly int _concurrency;

    public ServerStatusService(
        AppDbContext context,
        IMinecraftServerPingService ping,
        IMinecraftMetricsService metrics,
        IConfiguration configuration,
        ILogger<ServerStatusService> logger,
        IOptions<TelegramBotOptions>? telegramOptions = null,
        ServerAlertState? alertState = null,
        TelegramNotificationService? notifications = null)
    {
        _context = context;
        _ping = ping;
        _metrics = metrics;
        _logger = logger;
        _telegramOptions = telegramOptions;
        _alertState = alertState;
        _notifications = notifications;
        _concurrency = Math.Clamp(
            configuration.GetValue("ServerPing:Concurrency", 4), 1, 16);
    }

    /// <summary>Pings one configured server, refreshes metrics and writes a sample.</summary>
    public async Task<ServerStatusDto?> PingServerAsync(long serverId, CancellationToken ct = default)
    {
        var server = await _context.ServerManifests
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == serverId, ct);

        if (server == null)
            return null;

        var status = await _context.ServerStatuses
            .FirstOrDefaultAsync(s => s.ServerId == serverId, ct);

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var (ping, metrics) = await PingAndScrapeAsync(server, status, ct);

        if (status == null)
        {
            status = new ServerStatus { ServerId = serverId };
            _context.ServerStatuses.Add(status);
        }

        ApplyPing(status, ping, now);
        ApplyMetrics(status, metrics, now);
        _context.ServerMetricSamples.Add(CreateSample(serverId, status, ping, metrics, now));

        await _context.SaveChangesAsync(ct);
        await RaiseNotificationsAsync(server, status, ping, metrics, now, ct);
        return ServerStatusDto.From(server, status, now);
    }

    /// <summary>
    /// Pings every configured server (including inactive ones) with bounded concurrency,
    /// refreshes exporter metrics and persists all results in one batch.
    /// </summary>
    public async Task<ServerPingCycleResult> PingAllAsync(CancellationToken ct = default)
    {
        var servers = await _context.ServerManifests
            .AsNoTracking()
            .OrderBy(s => s.Id)
            .ToListAsync(ct);

        if (servers.Count == 0)
            return new ServerPingCycleResult(0, 0, 0);

        var ids = servers.Select(s => s.Id).ToList();
        var statuses = await _context.ServerStatuses
            .Where(s => ids.Contains(s.ServerId))
            .ToDictionaryAsync(s => s.ServerId, ct);

        var results = new ConcurrentDictionary<long, (MinecraftPingResult Ping, MinecraftMetricsResult? Metrics)>();
        using var semaphore = new SemaphoreSlim(_concurrency);

        var tasks = servers.Select(async server =>
        {
            await semaphore.WaitAsync(ct);
            try
            {
                statuses.TryGetValue(server.Id, out var currentStatus);
                results[server.Id] = await PingAndScrapeAsync(server, currentStatus, ct);
            }
            finally
            {
                semaphore.Release();
            }
        });

        await Task.WhenAll(tasks);

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var online = 0;
        var failed = 0;

        foreach (var server in servers)
        {
            if (!results.TryGetValue(server.Id, out var result))
                continue;

            if (!statuses.TryGetValue(server.Id, out var status))
            {
                status = new ServerStatus { ServerId = server.Id };
                _context.ServerStatuses.Add(status);
                statuses[server.Id] = status;
            }

            ApplyPing(status, result.Ping, now);
            ApplyMetrics(status, result.Metrics, now);
            _context.ServerMetricSamples.Add(
                CreateSample(server.Id, status, result.Ping, result.Metrics, now));

            if (result.Ping.IsOnline)
                online++;
            else
                failed++;
        }

        await _context.SaveChangesAsync(ct);

        foreach (var server in servers)
        {
            if (!results.TryGetValue(server.Id, out var result) ||
                !statuses.TryGetValue(server.Id, out var status))
            {
                continue;
            }

            await RaiseNotificationsAsync(server, status, result.Ping, result.Metrics, now, ct);
        }

        if (failed > 0)
        {
            _logger.LogInformation(
                "Server ping cycle finished: {Online}/{Total} online, {Failed} offline",
                online, servers.Count, failed);
        }

        return new ServerPingCycleResult(servers.Count, online, failed);
    }

    private async Task RaiseNotificationsAsync(
        ServerManifest server,
        ServerStatus status,
        MinecraftPingResult ping,
        MinecraftMetricsResult? metrics,
        long now,
        CancellationToken ct)
    {
        if (_alertState == null || _notifications == null)
            return;

        if (!server.IsActive)
        {
            _alertState.Reset(server.Id);
            return;
        }

        var options = _telegramOptions?.Value ?? new TelegramBotOptions();
        var tracker = _alertState.GetTracker(server.Id);

        var transition = tracker.ObservePing(
            ping.IsOnline,
            now,
            status.LastSuccessAt,
            options.ServerDownFailureThreshold);

        if (transition.EmitDown)
        {
            await _notifications.NotifyServerDownAsync(
                server, transition.LastSuccessAt, now, ct);
        }

        if (transition.EmitUp)
        {
            await _notifications.NotifyServerUpAsync(
                server,
                transition.OutageToken ?? now,
                transition.DowntimeSeconds ?? 0,
                status.LatencyMs,
                now,
                ct);
        }

        var hasMetricsSample = ping.IsOnline && metrics?.Success == true && metrics.Tps.HasValue;
        var lowTps = tracker.ObserveTps(
            hasMetricsSample,
            metrics?.Tps,
            options.ServerLowTpsThreshold,
            options.ServerLowTpsSamples,
            options.ServerLowTpsCooldownMinutes,
            now,
            out var triggeredAt);
        if (lowTps)
        {
            await _notifications.NotifyServerLowTpsAsync(
                server,
                metrics?.Tps ?? status.Tps ?? 0,
                status.Mspt,
                status.PlayersOnline,
                triggeredAt,
                ct);
        }
    }

    /// <summary>Current status of every active server, including "not checked yet".</summary>
    public async Task<IReadOnlyList<ServerStatusDto>> GetActiveStatusesAsync(CancellationToken ct = default)
    {
        var servers = await _context.ServerManifests
            .AsNoTracking()
            .Include(s => s.Status)
            .Where(s => s.IsActive)
            .OrderBy(s => s.Id)
            .ToListAsync(ct);

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return servers
            .Select(s => ServerStatusDto.From(s, s.Status, now))
            .ToList();
    }

    private async Task<(MinecraftPingResult Ping, MinecraftMetricsResult? Metrics)> PingAndScrapeAsync(
        ServerManifest server,
        ServerStatus? status,
        CancellationToken ct)
    {
        var pingTask = _ping.PingAsync(server.IpAddress, ct);
        var metricsTask = ScrapeMetricsAsync(server, status, ct);
        await Task.WhenAll(pingTask, metricsTask);
        return (await pingTask, await metricsTask);
    }

    private async Task<MinecraftMetricsResult?> ScrapeMetricsAsync(
        ServerManifest server,
        ServerStatus? status,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(server.MetricsUrl))
            return null;

        return await _metrics.ScrapeAsync(
            server.MetricsUrl,
            server.MetricsSkipTlsVerify,
            status?.TickCount,
            status?.TickSum,
            status?.MetricsCheckedAt,
            ct);
    }

    private static void ApplyPing(ServerStatus status, MinecraftPingResult result, long now)
    {
        status.IsOnline = result.IsOnline;
        status.PlayersOnline = result.IsOnline ? result.PlayersOnline : null;
        status.PlayersMax = result.IsOnline ? result.PlayersMax : null;
        status.VersionName = result.IsOnline ? result.VersionName : null;
        status.Motd = result.IsOnline ? result.Motd : null;
        status.LatencyMs = result.IsOnline ? result.LatencyMs : null;
        status.LastCheckedAt = now;

        if (result.IsOnline)
        {
            status.LastSuccessAt = now;
            status.LastError = null;
            status.OnlineSince ??= now;
        }
        else
        {
            status.LastError = Truncate(result.Error ?? "Server did not respond.", 500);
            status.OnlineSince = null;
        }
    }

    private static void ApplyMetrics(ServerStatus status, MinecraftMetricsResult? metrics, long now)
    {
        if (metrics == null)
        {
            // The metrics URL was removed: do not keep showing stale exporter values.
            status.Tps = null;
            status.Mspt = null;
            status.UptimeSeconds = null;
            status.MetricsCheckedAt = null;
            status.MetricsLastSuccessAt = null;
            status.MetricsError = null;
            status.TickCount = null;
            status.TickSum = null;
            return;
        }

        status.MetricsCheckedAt = now;

        if (!metrics.Success)
        {
            status.MetricsError = Truncate(metrics.Error ?? "Metrics request failed.", 500);
            return;
        }

        status.Tps = metrics.Tps;
        status.Mspt = metrics.Mspt;
        status.UptimeSeconds = metrics.UptimeSeconds;
        status.MetricsLastSuccessAt = now;
        status.MetricsError = null;
        status.TickCount = metrics.TickCount;
        status.TickSum = metrics.TickSum;
    }

    private static ServerMetricSample CreateSample(
        long serverId,
        ServerStatus status,
        MinecraftPingResult ping,
        MinecraftMetricsResult? metrics,
        long now)
    {
        var metricsOk = metrics?.Success == true;
        var online = ping.IsOnline;

        return new ServerMetricSample
        {
            ServerId = serverId,
            RecordedAt = now,
            IsOnline = online,
            PlayersOnline = online ? ping.PlayersOnline ?? (metricsOk ? metrics!.PlayersOnline : null) : null,
            PlayersMax = online ? ping.PlayersMax ?? (metricsOk ? metrics!.PlayersMax : null) : null,
            Tps = metricsOk ? metrics!.Tps : null,
            Mspt = metricsOk ? metrics!.Mspt : null,
            UptimeSeconds = metricsOk ? metrics!.UptimeSeconds : null,
            ApiUptimeSeconds = online && status.OnlineSince.HasValue
                ? Math.Max(0, now - status.OnlineSince.Value)
                : null,
            LatencyMs = online ? ping.LatencyMs : null
        };
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];
}
