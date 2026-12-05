namespace UnderMineApi.DTOs;

/// <summary>
/// Full server statistics view for the admin panel: current state, aggregate figures for
/// the selected window and a downsampled series suitable for charts.
/// </summary>
public class ServerStatsDto
{
    public long ServerId { get; set; }
    public string ServerName { get; set; } = string.Empty;
    public string Address { get; set; } = string.Empty;
    public string? MetricsUrl { get; set; }
    public bool MetricsConfigured { get; set; }

    public bool IsOnline { get; set; }
    public int? PlayersOnline { get; set; }
    public int? PlayersMax { get; set; }
    public string? VersionName { get; set; }
    public string? Motd { get; set; }
    public double? Tps { get; set; }
    public double? Mspt { get; set; }
    public long? UptimeSeconds { get; set; }
    public long? ApiUptimeSeconds { get; set; }
    public int? LatencyMs { get; set; }
    public long? OnlineSince { get; set; }
    public long? LastCheckedAt { get; set; }
    public long? LastSuccessAt { get; set; }
    public long? MetricsCheckedAt { get; set; }
    public long? MetricsLastSuccessAt { get; set; }
    public string? MetricsError { get; set; }

    public ServerStatsSummaryDto Summary { get; set; } = new();
    public IReadOnlyList<ServerStatsPointDto> Series { get; set; } = Array.Empty<ServerStatsPointDto>();
}

public class ServerStatsSummaryDto
{
    public int WindowHours { get; set; }
    public int SampleCount { get; set; }
    public double? AverageOnline { get; set; }
    public int? PeakOnline { get; set; }
    public double? AverageTps { get; set; }
    public double? MinTps { get; set; }
    public double? UptimePercent { get; set; }
}

public class ServerStatsPointDto
{
    public long Timestamp { get; set; }
    public bool IsOnline { get; set; }
    public int? PlayersOnline { get; set; }
    public int? PlayersMax { get; set; }
    public double? Tps { get; set; }
    public double? Mspt { get; set; }
    public long? UptimeSeconds { get; set; }
    public long? ApiUptimeSeconds { get; set; }
    public int? LatencyMs { get; set; }
}
