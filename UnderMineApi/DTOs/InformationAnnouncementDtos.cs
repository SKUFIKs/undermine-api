namespace UnderMineApi.DTOs;

public sealed class InformationAnnouncementDto
{
    public long Id { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public bool IsEnabled { get; set; }
    public long[] ChatIds { get; set; } = Array.Empty<long>();
    public string[] TargetRoles { get; set; } = Array.Empty<string>();
    public bool ExcludeBanned { get; set; }
    public DateTimeOffset? LastSentAt { get; set; }
    public int LastSentCount { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class InformationAnnouncementWriteDto
{
    public string Title { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public string Kind { get; set; } = "group";
    public bool IsEnabled { get; set; } = true;
    public long[] ChatIds { get; set; } = Array.Empty<long>();
    public string[] TargetRoles { get; set; } = Array.Empty<string>();
    public bool ExcludeBanned { get; set; } = true;
}

public sealed class InformationAnnouncementSendResponseDto
{
    public int Queued { get; set; }
    public int Skipped { get; set; }
    public int Total { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public DateTimeOffset? LastSentAt { get; set; }
}
