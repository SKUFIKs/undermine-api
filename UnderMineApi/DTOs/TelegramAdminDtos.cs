namespace UnderMineApi.DTOs;

public sealed class TelegramAdminMeDto
{
    public long UserId { get; set; }
    public string Username { get; set; } = string.Empty;
    public string RealName { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty;
    public List<string> Permissions { get; set; } = new();
    public bool MaintenanceEnabled { get; set; }
    public bool ClientDownloadsEnabled { get; set; }
    public int? NewReportsCount { get; set; }
}

public sealed class TelegramAdminUserSearchItemDto
{
    public long UserId { get; set; }
    public string Username { get; set; } = string.Empty;
    public string RealName { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty;
    public bool IsBanned { get; set; }
}

public sealed class TelegramAdminUserCardDto
{
    public long UserId { get; set; }
    public string Username { get; set; } = string.Empty;
    public string RealName { get; set; } = string.Empty;
    public string Uuid { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty;
    public long RegisteredAt { get; set; }
    public long? LastLoginAt { get; set; }
    public long PlayTime { get; set; }
    public int Murders { get; set; }
    public int Deaths { get; set; }
    public bool IsBanned { get; set; }
    public string? BanReason { get; set; }
    public long? BanExpiresAt { get; set; }
    public string? BannedBy { get; set; }
    public int TotalBansCount { get; set; }
    public bool CanBan { get; set; }
    public bool CanUnban { get; set; }
}

public sealed class TelegramAdminUpdateReportRequestDto
{
    public long ActorTelegramId { get; set; }
    public string? Status { get; set; }
    public string? AdminNote { get; set; }
    public string? AdminReply { get; set; }
}

public sealed class TelegramAdminBanRequestDto
{
    public long ActorTelegramId { get; set; }
    public string? Reason { get; set; }
    public long? ExpiresAt { get; set; }
}

public sealed class TelegramAdminBanResponseDto
{
    public bool Success { get; set; } = true;
    public long BanId { get; set; }
    public string Username { get; set; } = string.Empty;
    public long? ExpiresAt { get; set; }
}

public sealed class TelegramAdminUnbanRequestDto
{
    public long ActorTelegramId { get; set; }
}

public sealed class TelegramAdminUnbanResponseDto
{
    public bool Success { get; set; } = true;
    public string Username { get; set; } = string.Empty;
    public int RemovedBansCount { get; set; }
}

public sealed class TelegramAdminChatServerDto
{
    public long ServerId { get; set; }
    public string ServerName { get; set; } = string.Empty;
}

public sealed class TelegramAdminChatResponseDto
{
    public bool Enabled { get; set; }
    public List<ServerChatMessageDto> Items { get; set; } = new();
    public int TotalCount { get; set; }
    public int Page { get; set; }
    public int PageSize { get; set; }
    public int TotalPages { get; set; }
    public List<TelegramAdminChatServerDto> Servers { get; set; } = new();
}

public sealed class TelegramAdminMaintenanceRequestDto
{
    public long ActorTelegramId { get; set; }
    public bool Enabled { get; set; }
}

public sealed class TelegramAdminMaintenanceResponseDto
{
    public bool Enabled { get; set; }
}
