using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace UnderMineApi.Models;

public static class TelegramKnownChatTypes
{
    public const string Group = "group";
    public const string Supergroup = "supergroup";
    public const string Channel = "channel";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        Group, Supergroup, Channel
    };
}

public static class TelegramKnownChatBotStatuses
{
    public const string Member = "member";
    public const string Administrator = "administrator";
    public const string Left = "left";
    public const string Kicked = "kicked";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        Member, Administrator, Left, Kicked
    };

    public static bool IsActive(string? status) =>
        status is Member or Administrator;
}

/// <summary>
/// Group/channel where the Telegram bot was added. Synced by the bot on my_chat_member
/// updates and managed manually from the admin panel for announcement delivery.
/// </summary>
[Table("telegram_known_chats")]
public class TelegramKnownChat
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    [Column("chat_id")]
    public long ChatId { get; set; }

    [Required]
    [Column("chat_type")]
    [MaxLength(16)]
    public string ChatType { get; set; } = TelegramKnownChatTypes.Supergroup;

    [Required]
    [Column("title")]
    [MaxLength(255)]
    public string Title { get; set; } = string.Empty;

    [Column("username")]
    [MaxLength(64)]
    public string? Username { get; set; }

    [Required]
    [Column("bot_status")]
    [MaxLength(16)]
    public string BotStatus { get; set; } = TelegramKnownChatBotStatuses.Member;

    [Column("default_thread_id")]
    public int? DefaultThreadId { get; set; }

    [Column("is_announcement_enabled")]
    public bool IsAnnouncementEnabled { get; set; } = true;

    [Column("updated_at")]
    public DateTimeOffset UpdatedAt { get; set; }
}
