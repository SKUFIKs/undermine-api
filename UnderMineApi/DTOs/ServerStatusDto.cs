using UnderMineApi.Models;

namespace UnderMineApi.DTOs;

/// <summary>
/// Current Server List Ping state for one configured server. Returned in the admin
/// server list and by the public status endpoint. A missing status row means the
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

    public static ServerStatusDto From(ServerManifest server, ServerStatus? status) => new()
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
        LastError = status?.LastError
    };
}
