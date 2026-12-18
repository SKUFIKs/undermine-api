using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using UnderMineApi.Domain.Entities;

namespace UnderMineApi.Models;

[Table("applications")]
public class RecruitmentApplication
{
    [Key]
    [Column("id")]
    public long Id { get; set; }

    [Column("campaign_id")]
    public long CampaignId { get; set; }

    [Column("telegram_id")]
    public long TelegramId { get; set; }

    [Column("telegram_username")]
    [MaxLength(64)]
    public string? TelegramUsername { get; set; }

    [Column("user_id")]
    public long? UserId { get; set; }

    [Required]
    [Column("status")]
    [MaxLength(16)]
    public string Status { get; set; } = ApplicationStatuses.Pending;

    [Column("admin_note")]
    public string? AdminNote { get; set; }

    [Column("decision_comment")]
    public string? DecisionComment { get; set; }

    [Column("reviewed_by")]
    [MaxLength(100)]
    public string? ReviewedBy { get; set; }

    [Column("created_at")]
    public DateTimeOffset CreatedAt { get; set; }

    [Column("reviewed_at")]
    public DateTimeOffset? ReviewedAt { get; set; }

    public ApplicationCampaign? Campaign { get; set; }
    public UserAccount? User { get; set; }
    public List<ApplicationAnswer> Answers { get; set; } = new();
    public List<AccessGrant> Grants { get; set; } = new();
}
