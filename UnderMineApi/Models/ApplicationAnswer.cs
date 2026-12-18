using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace UnderMineApi.Models;

[Table("application_answers")]
public class ApplicationAnswer
{
    [Key]
    [Column("id")]
    public long Id { get; set; }

    [Column("application_id")]
    public long ApplicationId { get; set; }

    [Column("question_id")]
    public long? QuestionId { get; set; }

    [Column("sort_order")]
    public int SortOrder { get; set; }

    [Required]
    [Column("question_title_snapshot")]
    [MaxLength(300)]
    public string QuestionTitleSnapshot { get; set; } = string.Empty;

    [Required]
    [Column("answer_text")]
    public string AnswerText { get; set; } = string.Empty;

    [Required]
    [Column("answer_json")]
    public string AnswerJson { get; set; } = "null";

    public RecruitmentApplication? Application { get; set; }
    public ApplicationQuestion? Question { get; set; }
}
