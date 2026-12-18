namespace UnderMineApi.DTOs;

public sealed class SupportStatusDto
{
    public bool SupportEnabled { get; set; }
    public int? OpenTicketId { get; set; }
    public int CooldownSecondsLeft { get; set; }
}

public sealed class SupportUserProfileDto
{
    public bool Linked { get; set; }
    public long? UserId { get; set; }
    public string? Username { get; set; }
    public string? RealName { get; set; }
    public string? Role { get; set; }
    public long PlayTime { get; set; }
    public bool IsBanned { get; set; }
    public string? BanReason { get; set; }
    public DateTime? BanExpiresAt { get; set; }
}

public sealed class SupportCreateTicketRequestDto
{
    public long TelegramId { get; set; }
    public string? TelegramUsername { get; set; }
    public string MessageText { get; set; } = string.Empty;
    public bool HasAttachment { get; set; }
}

public sealed class SupportCreateTicketResponseDto
{
    public int TicketId { get; set; }
    public string Status { get; set; } = "open";
    public DateTimeOffset CreatedAt { get; set; }
    public SupportUserProfileDto User { get; set; } = new();
}

public sealed class SupportGroupMessageUpdateDto
{
    public long GroupChatId { get; set; }
    public int GroupMessageId { get; set; }
}

public sealed class SupportGroupMessageResponseDto
{
    public int TicketId { get; set; }
    public long GroupChatId { get; set; }
    public int GroupMessageId { get; set; }
}

public sealed class SupportUserMessageRequestDto
{
    public long TelegramId { get; set; }
    public string MessageText { get; set; } = string.Empty;
    public bool HasAttachment { get; set; }
}

public sealed class SupportUserMessageResponseDto
{
    public int TicketId { get; set; }
    public string Status { get; set; } = "open";
    public int ConsecutiveUserMessages { get; set; }
    public long MessageId { get; set; }
    public long? GroupChatId { get; set; }
    public int? GroupMessageId { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public SupportTicketDetailsDto? Ticket { get; set; }
}

public sealed class SupportTicketMessageDto
{
    public long Id { get; set; }
    public string SenderRole { get; set; } = "user";
    public string? SenderName { get; set; }
    public string MessageText { get; set; } = string.Empty;
    public bool HasAttachment { get; set; }
    public bool Delivered { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class SupportTicketDetailsDto
{
    public int Id { get; set; }
    public long TelegramId { get; set; }
    public string? TelegramUsername { get; set; }
    public string Status { get; set; } = "open";
    public long? GroupChatId { get; set; }
    public int? GroupMessageId { get; set; }
    public string? LastAdminName { get; set; }
    public int ConsecutiveUserMessages { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
    public SupportUserProfileDto User { get; set; } = new();
    public List<SupportTicketMessageDto> Messages { get; set; } = new();
}

public sealed class SupportAdminReplyRequestDto
{
    public long ActorTelegramId { get; set; }
    public string MessageText { get; set; } = string.Empty;
    public bool HasAttachment { get; set; }
    public bool? Delivered { get; set; }
}

public sealed class SupportAdminReplyResponseDto
{
    public int TicketId { get; set; }
    public long MessageId { get; set; }
    public string Status { get; set; } = "answered";
    public bool Delivered { get; set; }
    public long UserTelegramId { get; set; }
    public long? GroupChatId { get; set; }
    public int? GroupMessageId { get; set; }
    public string? LastAdminName { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class SupportCloseRequestDto
{
    public long ActorTelegramId { get; set; }
}

public sealed class SupportCloseResponseDto
{
    public int TicketId { get; set; }
    public string Status { get; set; } = "closed";
    public DateTimeOffset ClosedAt { get; set; }
    public long UserTelegramId { get; set; }
    public long? GroupChatId { get; set; }
    public int? GroupMessageId { get; set; }
    public string? LastAdminName { get; set; }
}

public sealed class SupportDeliveryUpdateDto
{
    public long ActorTelegramId { get; set; }
    public bool Delivered { get; set; }
}

public sealed class SupportDeliveryUpdateResponseDto
{
    public int TicketId { get; set; }
    public long MessageId { get; set; }
    public bool Delivered { get; set; }
}
