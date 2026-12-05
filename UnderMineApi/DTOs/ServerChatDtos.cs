using System.ComponentModel.DataAnnotations;

namespace UnderMineApi.DTOs;

/// <summary>Payload posted by the authmod running on a Minecraft server.</summary>
public class ServerChatIngestDto
{
    [Range(1, long.MaxValue)]
    public long ServerId { get; set; }

    [MaxLength(36)]
    public string? PlayerUuid { get; set; }

    [Required(AllowEmptyStrings = false)]
    [MaxLength(100)]
    public string PlayerName { get; set; } = string.Empty;

    [Required(AllowEmptyStrings = false)]
    [MaxLength(1000)]
    public string Message { get; set; } = string.Empty;

    /// <summary>Unix timestamp in milliseconds. The API falls back to its own clock when invalid.</summary>
    public long SentAt { get; set; }
}

public class ServerChatMessageDto
{
    public long Id { get; set; }
    public long ServerId { get; set; }
    public string ServerName { get; set; } = string.Empty;
    public string? PlayerUuid { get; set; }
    public string PlayerName { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public long SentAt { get; set; }
    public long ReceivedAt { get; set; }
}

public class ServerChatPageDto
{
    public IReadOnlyList<ServerChatMessageDto> Items { get; set; } = Array.Empty<ServerChatMessageDto>();
    public int TotalCount { get; set; }
    public int Page { get; set; }
    public int PageSize { get; set; }
    public int TotalPages { get; set; }
}
