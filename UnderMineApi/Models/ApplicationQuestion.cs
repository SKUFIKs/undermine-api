using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace UnderMineApi.Models;

[Table("application_questions")]
public class ApplicationQuestion
{
    [Key]
    [Column("id")]
    public long Id { get; set; }

    [Column("campaign_id")]
    public long CampaignId { get; set; }

    [Column("sort_order")]
    public int SortOrder { get; set; }

    [Required]
    [Column("title")]
    [MaxLength(300)]
    public string Title { get; set; } = string.Empty;

    [Column("help_text")]
    [MaxLength(2000)]
    public string? HelpText { get; set; }

    [Required]
    [Column("question_type")]
    [MaxLength(20)]
    public string QuestionType { get; set; } = ApplicationQuestionTypes.Text;

    [Column("is_required")]
    public bool IsRequired { get; set; }

    [Column("is_active")]
    public bool IsActive { get; set; } = true;

    [Required]
    [Column("config_json")]
    public string ConfigJson { get; set; } = "{}";

    public ApplicationCampaign? Campaign { get; set; }
}
