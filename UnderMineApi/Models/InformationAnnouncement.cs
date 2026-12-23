using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace UnderMineApi.Models;

public static class InformationAnnouncementKinds
{
    public const string Group = "group";
    public const string Direct = "direct";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        Group, Direct
    };
}

/// <summary>
/// Admin-authored informational announcement delivered either to selected Telegram chats or
/// directly to linked player accounts. Group chat ids and direct role filters are stored as
/// JSON arrays in text columns.
/// </summary>
[Table("information_announcements")]
public class InformationAnnouncement
{
    [Key]
    [Column("id")]
    public long Id { get; set; }

    [Required]
    [Column("title")]
    [MaxLength(200)]
    public string Title { get; set; } = string.Empty;

    [Required]
    [Column("text")]
    public string Text { get; set; } = string.Empty;

    [Required]
    [Column("kind")]
    [MaxLength(16)]
    public string Kind { get; set; } = InformationAnnouncementKinds.Group;

    [Column("is_enabled")]
    public bool IsEnabled { get; set; } = true;

    [Column("chat_ids_json")]
    public string? ChatIdsJson { get; set; }

    [Column("target_roles_json")]
    public string? TargetRolesJson { get; set; }

    [Column("exclude_banned")]
    public bool ExcludeBanned { get; set; } = true;

    [Column("last_sent_at")]
    public DateTimeOffset? LastSentAt { get; set; }

    [Column("last_sent_count")]
    public int LastSentCount { get; set; }

    [Column("created_at")]
    public DateTimeOffset CreatedAt { get; set; }

    [Column("updated_at")]
    public DateTimeOffset UpdatedAt { get; set; }
}
