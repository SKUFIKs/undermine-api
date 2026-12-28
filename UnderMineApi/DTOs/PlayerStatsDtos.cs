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

/// <summary>
/// Aggregated vanilla statistics for one player, summed across every server where the
/// player UUID has reported data. Values are normalized for profile rendering:
/// play time in seconds, distance in meters, damage in tenths of a health point
/// (20 units = one heart, 10 units = one health point).
/// </summary>
public sealed class PlayerProfileStatsDto
{
    public long PlayTimeSeconds { get; set; }
    public long DistanceMeters { get; set; }
    public long MobKills { get; set; }
    public long PlayerKills { get; set; }
    public long DamageDealt { get; set; }
    public long DamageTaken { get; set; }
    public long Deaths { get; set; }
    public bool HasServerStats { get; set; }
    public long? UpdatedAt { get; set; }
}

/// <summary>
/// Statistics block returned by <c>GET /api/v1.0/user_data/statistics</c>.
/// <see cref="PlayTime"/>, <see cref="Murders"/> and <see cref="Deaths"/> keep their
/// legacy meaning so old launcher versions continue to work.
/// </summary>
public sealed class UserProfileStatisticsDto
{
    /// <summary>Legacy total play time in minutes.</summary>
    public long PlayTime { get; set; }

    /// <summary>Legacy combined kill count (mobs + players).</summary>
    public long Murders { get; set; }

    public long Deaths { get; set; }

    public long PlayTimeSeconds { get; set; }
    public long DistanceMeters { get; set; }
    public long MobKills { get; set; }
    public long PlayerKills { get; set; }

    /// <summary>Vanilla damage_dealt stat (tenths of a health point).</summary>
    public long DamageDealt { get; set; }

    /// <summary>Vanilla damage_taken stat (tenths of a health point).</summary>
    public long DamageTaken { get; set; }

    public bool HasServerStats { get; set; }
    public long? UpdatedAt { get; set; }
}
