using UnderMineApi.Models;

namespace UnderMineApi.DTOs;

/// <summary>
/// Current Server List Ping and metrics state for one configured server. Returned in the
/// admin server list and by the public status endpoint. A missing status row means the
/// server has not been checked yet (<c>LastCheckedAt</c> is null).
/// </summary>
public class ServerStatusDto
{
    public long ServerId { get; set; }
    public string ServerName { get; set; } = string.Empty;
    public string Address { get; set; } = string.Empty;
    public bool IsOnline { get; set; }
    public int? PlayersOnline { get; set; }
    public int? PlayersMax { get; set; }
    public string? VersionName { get; set; }
    public string? Motd { get; set; }
    public int? LatencyMs { get; set; }
    public long? LastCheckedAt { get; set; }
    public long? LastSuccessAt { get; set; }
    public string? LastError { get; set; }

    /// <summary>Whether a metrics exporter URL is configured for this server.</summary>
    public bool MetricsConfigured { get; set; }

    /// <summary>Ticks per second from the metrics exporter.</summary>
    public double? Tps { get; set; }

    /// <summary>Milliseconds per tick from the metrics exporter.</summary>
    public double? Mspt { get; set; }

    /// <summary>Server process uptime reported by the metrics exporter.</summary>
    public long? UptimeSeconds { get; set; }

    /// <summary>Uptime observed by the API for the current online streak.</summary>
    public long? ApiUptimeSeconds { get; set; }

    /// <summary>Unix timestamp when the current API-observed online streak started.</summary>
    public long? OnlineSince { get; set; }

    public long? MetricsCheckedAt { get; set; }
    public long? MetricsLastSuccessAt { get; set; }
    public string? MetricsError { get; set; }

    public static ServerStatusDto From(
        ServerManifest server,
        ServerStatus? status,
        long? now = null)
    {
        var checkedAt = now ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var onlineSince = status?.OnlineSince;
        var apiUptime = status?.IsOnline == true && onlineSince.HasValue
            ? Math.Max(0, checkedAt - onlineSince.Value)
            : (long?)null;

        return new ServerStatusDto
        {
            ServerId = server.Id,
            ServerName = server.ServerName,
            Address = server.IpAddress,
            IsOnline = status?.IsOnline ?? false,
            PlayersOnline = status?.PlayersOnline,
            PlayersMax = status?.PlayersMax,
            VersionName = status?.VersionName,
            Motd = status?.Motd,
            LatencyMs = status?.LatencyMs,
            LastCheckedAt = status?.LastCheckedAt,
            LastSuccessAt = status?.LastSuccessAt,
            LastError = status?.LastError,
            MetricsConfigured = !string.IsNullOrWhiteSpace(server.MetricsUrl),
            Tps = status?.Tps,
            Mspt = status?.Mspt,
            UptimeSeconds = status?.UptimeSeconds,
            ApiUptimeSeconds = apiUptime,
            OnlineSince = onlineSince,
            MetricsCheckedAt = status?.MetricsCheckedAt,
            MetricsLastSuccessAt = status?.MetricsLastSuccessAt,
            MetricsError = status?.MetricsError
        };
    }
}
