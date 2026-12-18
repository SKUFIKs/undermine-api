using System.Text.Json;

namespace UnderMineApi.DTOs;

public sealed class TelegramNotificationLeaseRequestDto
{
    public int Limit { get; set; } = 20;
    public int LeaseSeconds { get; set; } = 60;
}

public sealed class TelegramLeasedNotificationDto
{
    public long Id { get; set; }
    public long ChatId { get; set; }
    public string EventType { get; set; } = string.Empty;
    public JsonElement Payload { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class TelegramLeaseNotificationsResponseDto
{
    public List<TelegramLeasedNotificationDto> Items { get; set; } = new();
}

public sealed class TelegramNotificationAckResultDto
{
    public long Id { get; set; }
    public string Outcome { get; set; } = string.Empty;
    public int? RetryAfterSeconds { get; set; }
    public string? Error { get; set; }
}

public sealed class TelegramAckNotificationsRequestDto
{
    public List<TelegramNotificationAckResultDto> Results { get; set; } = new();
}

public sealed class TelegramAckNotificationsResponseDto
{
    public int Processed { get; set; }
}

public sealed class TelegramNotificationPrefsDto
{
    public string Username { get; set; } = string.Empty;
    public string RealName { get; set; } = string.Empty;
    public bool LoginNewIp { get; set; } = true;
    public bool PasswordChanged { get; set; } = true;
    public bool BanEvents { get; set; } = true;
    public bool IsBotBlocked { get; set; }
}

public sealed class TelegramUpdateNotificationPrefsRequestDto
{
    public bool? LoginNewIp { get; set; }
    public bool? PasswordChanged { get; set; }
    public bool? BanEvents { get; set; }
}
