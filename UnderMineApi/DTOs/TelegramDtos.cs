using System.ComponentModel.DataAnnotations;

namespace UnderMineApi.DTOs;

/// <summary>Request sent by the Go bot after the player starts the deep link.</summary>
public class TelegramIssueCodeRequestDto
{
    [Required(AllowEmptyStrings = false)]
    public string LinkToken { get; set; } = string.Empty;

    public long TelegramId { get; set; }

    /// <summary>Optional: Telegram usernames are not guaranteed to exist or stay stable.</summary>
    public string? TelegramUsername { get; set; }
}

public class TelegramIssueCodeResponseDto
{
    public string Code { get; set; } = string.Empty;
    public DateTime ExpiresAt { get; set; }
    public int ExpiresInSeconds { get; set; }
    public string Username { get; set; } = string.Empty;
    public string RealName { get; set; } = string.Empty;
    public string Purpose { get; set; } = string.Empty;
}

public class TelegramConfirmRequestDto
{
    public Guid ChallengeId { get; set; }

    [Required(AllowEmptyStrings = false)]
    public string Code { get; set; } = string.Empty;
}

public class TelegramResendRequestDto
{
    public Guid ChallengeId { get; set; }
}

public class TelegramChallengeResponseDto
{
    public Guid ChallengeId { get; set; }
    public string BotLink { get; set; } = string.Empty;
    public DateTime ExpiresAt { get; set; }
}

public class TelegramUserStatisticsDto
{
    /// <summary>Legacy total play time in seconds; aggregated server value when available.</summary>
    public long PlayTime { get; set; }

    /// <summary>Legacy combined kills (mobs + players) when server stats are available.</summary>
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
}

/// <summary>Read-only player profile exposed to the bot for future /profile commands.</summary>
public class TelegramUserProfileDto
{
    public long UserId { get; set; }
    public string Username { get; set; } = string.Empty;
    public string RealName { get; set; } = string.Empty;
    public string Uuid { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty;
    public long? RegisteredAt { get; set; }
    public long? LastLoginAt { get; set; }
    public bool IsBanned { get; set; }
    public string? BanReason { get; set; }
    public DateTime? BanExpiresAt { get; set; }
    public int TotalBansCount { get; set; }
    public DateTime? TelegramLinkedAt { get; set; }
    public bool VerificationRequired { get; set; }
    public TelegramUserStatisticsDto Statistics { get; set; } = new();
}
