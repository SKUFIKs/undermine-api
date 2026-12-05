using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using UnderMineApi.Data;
using UnderMineApi.DTOs;
using UnderMineApi.Models;

namespace UnderMineApi.Services;

public sealed record ServerPingCycleResult(int Total, int Online, int Failed);

/// <summary>
/// Persists Server List Ping results and exposes the latest status to the admin panel
/// and to the authenticated public status endpoint.
/// </summary>
public sealed class ServerStatusService
{
    private readonly AppDbContext _context;
    private readonly IMinecraftServerPingService _ping;
    private readonly ILogger<ServerStatusService> _logger;
    private readonly int _concurrency;

    public ServerStatusService(
        AppDbContext context,
        IMinecraftServerPingService ping,
        IConfiguration configuration,
        ILogger<ServerStatusService> logger)
    {
        _context = context;
        _ping = ping;
        _logger = logger;
        _concurrency = Math.Clamp(
            configuration.GetValue("ServerPing:Concurrency", 4), 1, 16);
    }

    /// <summary>Pings one configured server and upserts its status row.</summary>
    public async Task<ServerStatusDto?> PingServerAsync(long serverId, CancellationToken ct = default)
    {
        var server = await _context.ServerManifests
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == serverId, ct);

        if (server == null)
            return null;

        var result = await _ping.PingAsync(server.IpAddress, ct);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var status = await _context.ServerStatuses
            .FirstOrDefaultAsync(s => s.ServerId == serverId, ct);

        if (status == null)
        {
            status = new ServerStatus { ServerId = serverId };
            _context.ServerStatuses.Add(status);
        }

        Apply(status, result, now);
        await _context.SaveChangesAsync(ct);

        return ServerStatusDto.From(server, status);
    }

    /// <summary>
    /// Pings every configured server (including inactive ones) with bounded concurrency
    /// and persists all results in one batch. Used by the background monitor.
    /// </summary>
    public async Task<ServerPingCycleResult> PingAllAsync(CancellationToken ct = default)
    {
        var servers = await _context.ServerManifests
            .AsNoTracking()
            .OrderBy(s => s.Id)
            .ToListAsync(ct);

        if (servers.Count == 0)
            return new ServerPingCycleResult(0, 0, 0);

        var results = new ConcurrentDictionary<long, MinecraftPingResult>();
        using var semaphore = new SemaphoreSlim(_concurrency);

        var tasks = servers.Select(async server =>
        {
            await semaphore.WaitAsync(ct);
            try
            {
                results[server.Id] = await _ping.PingAsync(server.IpAddress, ct);
            }
            finally
            {
                semaphore.Release();
            }
        });

        await Task.WhenAll(tasks);

        var ids = servers.Select(s => s.Id).ToList();
        var statuses = await _context.ServerStatuses
            .Where(s => ids.Contains(s.ServerId))
            .ToDictionaryAsync(s => s.ServerId, ct);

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

            Apply(status, result, now);

            if (result.IsOnline)
                online++;
            else
                failed++;
        }

        await _context.SaveChangesAsync(ct);

        if (failed > 0)
        {
            _logger.LogInformation(
                "Server ping cycle finished: {Online}/{Total} online, {Failed} offline",
                online, servers.Count, failed);
        }

        return new ServerPingCycleResult(servers.Count, online, failed);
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

        return servers
            .Select(s => ServerStatusDto.From(s, s.Status))
            .ToList();
    }

    private static void Apply(ServerStatus status, MinecraftPingResult result, long now)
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
        }
        else
        {
            status.LastError = Truncate(result.Error ?? "Server did not respond.", 500);
        }
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];
}
