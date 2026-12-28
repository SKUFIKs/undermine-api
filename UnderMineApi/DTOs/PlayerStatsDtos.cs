using System.ComponentModel.DataAnnotations;

namespace UnderMineApi.DTOs;

/// <summary>Batched player statistics payload posted by the authmod running on a Minecraft server.</summary>
public class PlayerStatsIngestDto
{
    [Range(1, long.MaxValue)]
    public long ServerId { get; set; }

    [MaxLength(36)]
    public string? PlayerUuid { get; set; }

    [Required(AllowEmptyStrings = false)]
    [MaxLength(100)]
    public string PlayerName { get; set; } = string.Empty;

    /// <summary>Unix timestamp in milliseconds. The API falls back to its own clock when invalid.</summary>
    public long ReportedAt { get; set; }

    [Required]
    [MaxLength(5000)]
    public IReadOnlyList<PlayerStatEntryDto>? Stats { get; set; } = Array.Empty<PlayerStatEntryDto>();
}

/// <summary>One changed statistic: cumulative total after the change and when it last changed.</summary>
public class PlayerStatEntryDto
{
    [Required(AllowEmptyStrings = false)]
    [MaxLength(64)]
    public string Type { get; set; } = string.Empty;

    [Required(AllowEmptyStrings = false)]
    [MaxLength(128)]
    public string Id { get; set; } = string.Empty;

    [Range(0, int.MaxValue)]
    public long Total { get; set; }

    /// <summary>Unix timestamp in milliseconds of the last award in this report.</summary>
    public long UpdatedAt { get; set; }
}

public class PlayerStatDto
{
    public long ServerId { get; set; }
    public string ServerName { get; set; } = string.Empty;
    public string PlayerUuid { get; set; } = string.Empty;
    public string PlayerName { get; set; } = string.Empty;
    public string StatType { get; set; } = string.Empty;
    public string StatId { get; set; } = string.Empty;
    public long Total { get; set; }
    public long UpdatedAt { get; set; }
    public long ReceivedAt { get; set; }
}

public class PlayerStatsPageDto
{
    public IReadOnlyList<PlayerStatDto> Items { get; set; } = Array.Empty<PlayerStatDto>();
    public int TotalCount { get; set; }
    public int Page { get; set; }
    public int PageSize { get; set; }
    public int TotalPages { get; set; }
}
