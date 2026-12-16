namespace UnderMineApi.DTOs;

/// <summary>Public active server statuses exposed to the Telegram bot.</summary>
public sealed class TelegramServersResponseDto
{
    public List<TelegramServerStatusDto> Servers { get; set; } = new();
}

public sealed class TelegramServerStatusDto
{
    public long ServerId { get; set; }
    public string ServerName { get; set; } = string.Empty;
    public string GameVersion { get; set; } = string.Empty;
    public string LoaderType { get; set; } = string.Empty;
    public bool IsOnline { get; set; }
    public int? PlayersOnline { get; set; }
    public int? PlayersMax { get; set; }
    public int? LatencyMs { get; set; }
    public long? UptimeSeconds { get; set; }
    public long? LastCheckedAt { get; set; }
}

public sealed class TelegramUnlinkResponseDto
{
    public bool Success { get; set; }
    public string Username { get; set; } = string.Empty;
    public string RealName { get; set; } = string.Empty;
    public bool VerificationRequired { get; set; }
}
