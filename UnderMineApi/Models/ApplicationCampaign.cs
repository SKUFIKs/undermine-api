using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace UnderMineApi.Models;

[Table("application_campaigns")]
public class ApplicationCampaign
{
    [Key]
    [Column("id")]
    public long Id { get; set; }

    [Required]
    [Column("slug")]
    [MaxLength(80)]
    public string Slug { get; set; } = string.Empty;

    [Required]
    [Column("title")]
    [MaxLength(200)]
    public string Title { get; set; } = string.Empty;

    [Column("description")]
    public string? Description { get; set; }

    [Required]
    [Column("status")]
    [MaxLength(16)]
    public string Status { get; set; } = ApplicationCampaignStatuses.Draft;

    [Required]
    [Column("kind")]
    [MaxLength(16)]
    public string Kind { get; set; } = ApplicationCampaignKinds.Recruitment;

    [Column("grants_access")]
    public bool GrantsAccess { get; set; }

    [Column("permissions_json")]
    public string? PermissionsJson { get; set; }

    [Column("require_linked_account")]
    public bool RequireLinkedAccount { get; set; }

    [Column("max_approved")]
    public int? MaxApproved { get; set; }

    [Column("allow_resubmit_after_reject")]
    public bool AllowResubmitAfterReject { get; set; }

    [Column("resubmit_cooldown_hours")]
    public int ResubmitCooldownHours { get; set; }

    [Column("welcome_message")]
    public string? WelcomeMessage { get; set; }

    [Column("approved_message")]
    public string? ApprovedMessage { get; set; }

    [Column("rejected_message")]
    public string? RejectedMessage { get; set; }

    [Column("completion_message")]
    [MaxLength(4000)]
    public string? CompletionMessage { get; set; }

    [Column("announce_on_open")]
    public bool AnnounceOnOpen { get; set; }

    [Column("announcement_chat_ids_json")]
    public string? AnnouncementChatIdsJson { get; set; }

    [Column("announcement_text")]
    public string? AnnouncementText { get; set; }

    [Column("announced_at")]
    public DateTimeOffset? AnnouncedAt { get; set; }

    [Column("starts_at")]
    public DateTimeOffset? StartsAt { get; set; }

    [Column("ends_at")]
    public DateTimeOffset? EndsAt { get; set; }

    [Column("created_at")]
    public DateTimeOffset CreatedAt { get; set; }

    [Column("updated_at")]
    public DateTimeOffset UpdatedAt { get; set; }

    [Required]
    [Column("created_by")]
    [MaxLength(100)]
    public string CreatedBy { get; set; } = string.Empty;

    public List<ApplicationQuestion> Questions { get; set; } = new();
    public List<RecruitmentApplication> Applications { get; set; } = new();
}
