namespace UnderMineApi.DTOs;

public sealed class AccessGateSettingsDto
{
    public bool Enabled { get; set; }
    public bool ProtectDownloads { get; set; } = true;
    public bool ProtectCleanArchives { get; set; } = true;
    public List<string> DefaultPermissions { get; set; } = new();
    public string Message { get; set; } = string.Empty;
}

public sealed class AccessGateSettingsUpdateDto
{
    public bool Enabled { get; set; }
    public bool ProtectDownloads { get; set; } = true;
    public bool ProtectCleanArchives { get; set; } = true;
    public List<string>? DefaultPermissions { get; set; }
    public string? Message { get; set; }
}

public sealed class AccessGrantDto
{
    public long Id { get; set; }
    public long? TelegramId { get; set; }
    public long? UserId { get; set; }
    public string? Username { get; set; }
    public string SourceType { get; set; } = string.Empty;
    public List<string> Permissions { get; set; } = new();
    public long? CampaignId { get; set; }
    public string? CampaignTitle { get; set; }
    public long? ApplicationId { get; set; }
    public string GrantedBy { get; set; } = string.Empty;
    public string? Reason { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public bool IsActive { get; set; }
}

public sealed class AccessGrantCreateDto
{
    public long? TelegramId { get; set; }
    public long? UserId { get; set; }
    public List<string>? Permissions { get; set; }
    public string? Reason { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
}

public sealed class AccessGrantUpdateDto
{
    public List<string>? Permissions { get; set; }
    public string? Reason { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
}

public sealed class AccessGrantRevokeDto
{
    public string? Reason { get; set; }
}

public sealed class AccessGrantListPageDto
{
    public List<AccessGrantDto> Items { get; set; } = new();
    public int Total { get; set; }
    public int Page { get; set; }
    public int PageSize { get; set; }
    public int TotalPages { get; set; }
}
