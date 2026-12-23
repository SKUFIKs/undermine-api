using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace UnderMineApi.Models;

public static class TelegramNotificationStatuses
{
    public const string Pending = "pending";
    public const string Leased = "leased";
    public const string Sent = "sent";
    public const string Failed = "failed";
    public const string Blocked = "blocked";
}

public static class TelegramNotificationEventTypes
{
    public const string LoginNewIp = "auth.login_new_ip";
    public const string PasswordChanged = "auth.password_changed";
    public const string AccountBanned = "account.banned";
    public const string AccountUnbanned = "account.unbanned";
    public const string ServerDown = "server.down";
    public const string ServerUp = "server.up";
    public const string ServerLowTps = "server.low_tps";
    public const string BuildCompleted = "build.completed";
    public const string BuildFailed = "build.failed";
    public const string ReportCreated = "report.created";
    public const string ReportStatusChanged = "report.status_changed";
    public const string ReportReply = "report.reply";
    public const string ApplicationSubmitted = "application.submitted";
    public const string ApplicationApproved = "application.approved";
    public const string ApplicationRejected = "application.rejected";
    public const string ApplicationCampaignAnnounced = "application.campaign_announced";
    public const string AnnouncementGroup = "announcement.group";
    public const string AnnouncementDirect = "announcement.direct";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        LoginNewIp,
        PasswordChanged,
        AccountBanned,
        AccountUnbanned,
        ServerDown,
        ServerUp,
        ServerLowTps,
        BuildCompleted,
        BuildFailed,
        ReportCreated,
        ReportStatusChanged,
        ReportReply,
        ApplicationSubmitted,
        ApplicationApproved,
        ApplicationRejected,
        ApplicationCampaignAnnounced,
        AnnouncementGroup,
        AnnouncementDirect
    };
}

/// <summary>
/// Transactional outbox row consumed by the Go bot pull-worker. Personal notifications carry
/// the linked account id; team alerts routed to the configured admin chat leave it null.
/// </summary>
[Table("telegram_notifications")]
public class TelegramNotification
{
    [Key]
    [Column("id")]
    public long Id { get; set; }

    [Column("user_id")]
    public long? UserId { get; set; }

    [Column("chat_id")]
    public long ChatId { get; set; }

    [Required]
    [Column("event_type")]
    [MaxLength(64)]
    public string EventType { get; set; } = string.Empty;

    [Required]
    [Column("payload_json")]
    public string PayloadJson { get; set; } = "{}";

    [Required]
    [Column("status")]
    [MaxLength(16)]
    public string Status { get; set; } = TelegramNotificationStatuses.Pending;

    [Column("attempts")]
    public int Attempts { get; set; }

    [Column("next_attempt_at")]
    public DateTimeOffset NextAttemptAt { get; set; }

    [Column("leased_until")]
    public DateTimeOffset? LeasedUntil { get; set; }

    [Column("dedup_key")]
    [MaxLength(128)]
    public string? DedupKey { get; set; }

    [Column("last_error")]
    [MaxLength(500)]
    public string? LastError { get; set; }

    [Column("created_at")]
    public DateTimeOffset CreatedAt { get; set; }

    [Column("processed_at")]
    public DateTimeOffset? ProcessedAt { get; set; }
}

/// <summary>
/// Per-account notification subscriptions. Missing rows use all-enabled defaults and are
/// created lazily on PATCH or when the bot reports 403 Forbidden for the chat.
/// </summary>
[Table("telegram_notification_prefs")]
public class TelegramNotificationPrefs
{
    [Key]
    [Column("user_id")]
    public long UserId { get; set; }

    [Column("login_new_ip")]
    public bool LoginNewIp { get; set; } = true;

    [Column("password_changed")]
    public bool PasswordChanged { get; set; } = true;

    [Column("ban_events")]
    public bool BanEvents { get; set; } = true;

    [Column("is_bot_blocked")]
    public bool IsBotBlocked { get; set; }

    [Column("updated_at")]
    public DateTimeOffset UpdatedAt { get; set; }
}
