using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using UnderMineApi.Domain.Entities;

namespace UnderMineApi.Models;

[Table("access_grants")]
public class AccessGrant
{
    [Key]
    [Column("id")]
    public long Id { get; set; }

    [Column("telegram_id")]
    public long? TelegramId { get; set; }

    [Column("user_id")]
    public long? UserId { get; set; }

    [Required]
    [Column("source_type")]
    [MaxLength(16)]
    public string SourceType { get; set; } = AccessGrantSourceTypes.Manual;

    [Column("permissions_json")]
    public string? PermissionsJson { get; set; }

    [Column("campaign_id")]
    public long? CampaignId { get; set; }

    [Column("application_id")]
    public long? ApplicationId { get; set; }

    [Required]
    [Column("granted_by")]
    [MaxLength(100)]
    public string GrantedBy { get; set; } = string.Empty;

    [Column("reason")]
    [MaxLength(1000)]
    public string? Reason { get; set; }

    [Column("expires_at")]
    public DateTimeOffset? ExpiresAt { get; set; }

    [Column("revoked_at")]
    public DateTimeOffset? RevokedAt { get; set; }

    [Column("created_at")]
    public DateTimeOffset CreatedAt { get; set; }

    public UserAccount? User { get; set; }
    public ApplicationCampaign? Campaign { get; set; }
    public RecruitmentApplication? Application { get; set; }
}
