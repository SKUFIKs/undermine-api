using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace UnderMineApi.Domain.Entities;

/// <summary>
/// One Telegram verification challenge. The launcher receives a deep link with the raw
/// <c>link_</c> token; only its SHA-256 hash is stored here. After the player starts the bot,
/// the API issues a six-digit code and stores only its HMAC. The raw token and code are never
/// persisted or logged.
/// </summary>
[Table("telegram_verifications")]
public class TelegramVerification
{
    [Key]
    [Column("id")]
    public long Id { get; set; }

    /// <summary>Identifier returned to the launcher; safe to expose.</summary>
    [Column("challenge_id")]
    public Guid ChallengeId { get; set; }

    [Column("user_id")]
    public long UserId { get; set; }

    /// <summary><c>register</c> or <c>link</c>.</summary>
    [Required]
    [Column("purpose")]
    [MaxLength(32)]
    public string Purpose { get; set; } = string.Empty;

    /// <summary>SHA-256 hex of the raw token (without the public <c>link_</c> prefix).</summary>
    [Required]
    [Column("link_token_hash")]
    [MaxLength(64)]
    public string LinkTokenHash { get; set; } = string.Empty;

    /// <summary>HMAC-SHA256 hex of the six-digit code; null until the bot requests a code.</summary>
    [Column("code_hash")]
    [MaxLength(64)]
    public string? CodeHash { get; set; }

    [Column("pending_telegram_id")]
    public long? PendingTelegramId { get; set; }

    [Column("pending_telegram_username")]
    [MaxLength(64)]
    public string? PendingTelegramUsername { get; set; }

    [Column("attempts")]
    public int Attempts { get; set; }

    [Column("expires_at")]
    public DateTime ExpiresAt { get; set; }

    [Column("code_expires_at")]
    public DateTime? CodeExpiresAt { get; set; }

    [Column("consumed_at")]
    public DateTime? ConsumedAt { get; set; }

    [Column("created_at")]
    public DateTime CreatedAt { get; set; }

    [Column("created_ip")]
    [MaxLength(64)]
    public string? CreatedIp { get; set; }

    [ForeignKey(nameof(UserId))]
    public virtual UserAccount User { get; set; } = null!;
}
