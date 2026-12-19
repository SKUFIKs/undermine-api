namespace UnderMineApi.DTOs;

/// <summary>Payload sent by the Telegram bot when my_chat_member changes.</summary>
public sealed class TelegramKnownChatSyncDto
{
    public long ChatId { get; set; }
    public string ChatType { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string? Username { get; set; }
    public string BotStatus { get; set; } = string.Empty;
    public int? DefaultThreadId { get; set; }
    public bool? IsAnnouncementEnabled { get; set; }
    public bool? IsSupportGroup { get; set; }
}

/// <summary>Known group/channel with the current bot membership and announcement switch.</summary>
public sealed class TelegramKnownChatDto
{
    public long ChatId { get; set; }
    public string ChatType { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string? Username { get; set; }
    public string BotStatus { get; set; } = string.Empty;
    public int? DefaultThreadId { get; set; }
    public bool IsAnnouncementEnabled { get; set; }
    public long UpdatedAt { get; set; }
}

/// <summary>Manual chat/topic registration from the admin panel.</summary>
public sealed class AnnouncementChatWriteDto
{
    public long ChatId { get; set; }
    public string? ChatType { get; set; }
    public string? Title { get; set; }
    public string? Username { get; set; }
    public int? DefaultThreadId { get; set; }
    public bool? IsAnnouncementEnabled { get; set; }
}

public sealed class ApplicationCampaignAnnounceRequestDto
{
    public List<long> ChatIds { get; set; } = new();
    public string? MessageText { get; set; }
}

public sealed class ApplicationCampaignAnnounceResponseDto
{
    public int Queued { get; set; }
    public List<long> ChatIds { get; set; } = new();
    public string Message { get; set; } = string.Empty;
}
