using System.Text.Json;
using System.Text.Json.Serialization;
using UnderMineApi.Models;

namespace UnderMineApi.DTOs;

public sealed class ApplicationQuestionOptionDto
{
    public string Value { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
}

public sealed class ApplicationQuestionConfigDto
{
    public int? MinLength { get; set; }
    public int? MaxLength { get; set; }
    public decimal? Min { get; set; }
    public decimal? Max { get; set; }
    public bool? IntegerOnly { get; set; }
    public int? MinSelected { get; set; }
    public int? MaxSelected { get; set; }
    public List<ApplicationQuestionOptionDto>? Options { get; set; }
    public string? MinLabel { get; set; }
    public string? MaxLabel { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class ApplicationQuestionDto
{
    public long Id { get; set; }
    public long CampaignId { get; set; }
    public int SortOrder { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? HelpText { get; set; }
    public string QuestionType { get; set; } = string.Empty;
    public bool IsRequired { get; set; }
    public bool IsActive { get; set; }
    public int AnswerCount { get; set; }
    public bool HasAnswers => AnswerCount > 0;
    public ApplicationQuestionConfigDto Config { get; set; } = new();
}

public sealed class ApplicationQuestionDeleteResultDto
{
    public long Id { get; set; }
    public bool Deleted { get; set; }
    public bool Deactivated { get; set; }
    public bool HasAnswers { get; set; }
    public string Message { get; set; } = string.Empty;
}

public sealed class ApplicationQuestionWriteDto
{
    public int? SortOrder { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? HelpText { get; set; }
    public string QuestionType { get; set; } = string.Empty;
    public bool IsRequired { get; set; }
    public bool IsActive { get; set; } = true;
    public ApplicationQuestionConfigDto? Config { get; set; }
}

public sealed class ApplicationQuestionsReorderDto
{
    public List<long> QuestionIds { get; set; } = new();
}

public sealed class ApplicationCampaignDto
{
    public long Id { get; set; }
    public string Slug { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string Status { get; set; } = string.Empty;
    public string Kind { get; set; } = ApplicationCampaignKinds.Recruitment;
    public bool GrantsAccess { get; set; }
    public List<string> Permissions { get; set; } = new();
    public bool RequireLinkedAccount { get; set; }
    public int? MaxApproved { get; set; }
    public bool AllowResubmitAfterReject { get; set; }
    public int ResubmitCooldownHours { get; set; }
    public string? WelcomeMessage { get; set; }
    public string? ApprovedMessage { get; set; }
    public string? RejectedMessage { get; set; }
    public string? CompletionMessage { get; set; }
    public bool AnnounceOnOpen { get; set; }
    public List<long> AnnouncementChatIds { get; set; } = new();
    public string? AnnouncementText { get; set; }
    public DateTimeOffset? AnnouncedAt { get; set; }
    public DateTimeOffset? StartsAt { get; set; }
    public DateTimeOffset? EndsAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string CreatedBy { get; set; } = string.Empty;
    public int QuestionCount { get; set; }
    public int ApplicationCount { get; set; }
    public int ApprovedCount { get; set; }
    public List<ApplicationQuestionDto>? Questions { get; set; }
}

public sealed class ApplicationCampaignWriteDto
{
    public string Slug { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string? Status { get; set; }
    public string? Kind { get; set; }
    public bool GrantsAccess { get; set; }
    public List<string>? Permissions { get; set; }
    public bool RequireLinkedAccount { get; set; }
    public int? MaxApproved { get; set; }
    public bool AllowResubmitAfterReject { get; set; }
    public int? ResubmitCooldownHours { get; set; }
    public string? WelcomeMessage { get; set; }
    public string? ApprovedMessage { get; set; }
    public string? RejectedMessage { get; set; }
    public string? CompletionMessage { get; set; }
    public bool AnnounceOnOpen { get; set; }
    public List<long>? AnnouncementChatIds { get; set; }
    public string? AnnouncementText { get; set; }
    public DateTimeOffset? StartsAt { get; set; }
    public DateTimeOffset? EndsAt { get; set; }
}

public sealed class ApplicationCampaignStatusDto
{
    public string Status { get; set; } = string.Empty;
}

public class ApplicationListItemDto
{
    public long Id { get; set; }
    public long CampaignId { get; set; }
    public string CampaignKind { get; set; } = ApplicationCampaignKinds.Recruitment;
    public string CampaignSlug { get; set; } = string.Empty;
    public string CampaignTitle { get; set; } = string.Empty;
    public long TelegramId { get; set; }
    public string? TelegramUsername { get; set; }
    public long? UserId { get; set; }
    public string? Username { get; set; }
    public string Status { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ReviewedAt { get; set; }
    public string? ReviewedBy { get; set; }
}

public sealed class ApplicationAnswerDto
{
    public long? QuestionId { get; set; }
    public int SortOrder { get; set; }
    public string QuestionTitle { get; set; } = string.Empty;
    public string? QuestionType { get; set; }
    public string AnswerText { get; set; } = string.Empty;
    public JsonElement? Value { get; set; }
}

public sealed class ApplicationDetailDto : ApplicationListItemDto
{
    public string? AdminNote { get; set; }
    public string? DecisionComment { get; set; }
    public bool CampaignGrantsAccess { get; set; }
    public List<ApplicationAnswerDto> Answers { get; set; } = new();
}

public sealed class ApplicationListPageDto
{
    public List<ApplicationListItemDto> Items { get; set; } = new();
    public int Total { get; set; }
    public int Page { get; set; }
    public int PageSize { get; set; }
    public int TotalPages { get; set; }
}

public sealed class ApplicationReviewDto
{
    public string? AdminNote { get; set; }
}

public sealed class ApplicationNoteUpdateDto
{
    public string? AdminNote { get; set; }
}

public sealed class ApplicationDecisionDto
{
    public string Decision { get; set; } = string.Empty;
    public string? Comment { get; set; }
    public string? AdminNote { get; set; }
}

public sealed class ApplicationDecisionResponseDto
{
    public long Id { get; set; }
    public string Status { get; set; } = string.Empty;
    public long? GrantId { get; set; }
    public bool NotificationQueued { get; set; }
}

public sealed class TelegramOpenCampaignsDto
{
    public List<TelegramOpenCampaignDto> Campaigns { get; set; } = new();
}

public sealed class TelegramApplicationAvailabilityDto
{
    public bool HasRecruitment { get; set; }
    public bool HasSurvey { get; set; }
    public bool HasAny { get; set; }
    public int RecruitmentCount { get; set; }
    public int SurveyCount { get; set; }
    public DateTimeOffset CheckedAt { get; set; }
}

public sealed class TelegramOpenCampaignDto
{
    public long Id { get; set; }
    public string Slug { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string Kind { get; set; } = ApplicationCampaignKinds.Recruitment;
    public string? CompletionMessage { get; set; }
    public string? WelcomeMessage { get; set; }
    public bool RequireLinkedAccount { get; set; }
    public bool CanApply { get; set; }
    public string? BlockedReason { get; set; }
    public long? ActiveApplicationId { get; set; }
    public string? ActiveApplicationStatus { get; set; }
    public DateTimeOffset? CooldownEndsAt { get; set; }
    public bool GrantsAccess { get; set; }
    public int? MaxApproved { get; set; }
    public int ApprovedCount { get; set; }
    public TelegramCurrentApplicationDto? CurrentApplication { get; set; }
}

public sealed class TelegramCurrentApplicationDto
{
    public long Id { get; set; }
    public string Status { get; set; } = string.Empty;
    public string? DecisionComment { get; set; }
    public DateTimeOffset? ReviewedAt { get; set; }
}

public sealed class TelegramApplicationCampaignDto
{
    public long Id { get; set; }
    public string Slug { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string Kind { get; set; } = ApplicationCampaignKinds.Recruitment;
    public string? CompletionMessage { get; set; }
    public string? WelcomeMessage { get; set; }
    public string Status { get; set; } = string.Empty;
    public bool RequireLinkedAccount { get; set; }
    public DateTimeOffset? StartsAt { get; set; }
    public DateTimeOffset? EndsAt { get; set; }
    public List<ApplicationQuestionDto> Questions { get; set; } = new();
    public TelegramOpenCampaignDto Availability { get; set; } = new();
}

public sealed class TelegramApplicationAnswerDto
{
    public long QuestionId { get; set; }
    public JsonElement? Value { get; set; }
}

public sealed class TelegramApplicationSubmitDto
{
    public long TelegramId { get; set; }
    public string? TelegramUsername { get; set; }
    public long CampaignId { get; set; }
    public List<TelegramApplicationAnswerDto> Answers { get; set; } = new();
}

public sealed class TelegramApplicationWithdrawDto
{
    public long TelegramId { get; set; }
}

public sealed class TelegramApplicationSubmitResponseDto
{
    public long ApplicationId { get; set; }
    public string Status { get; set; } = string.Empty;
    public string Kind { get; set; } = ApplicationCampaignKinds.Recruitment;
    public string? CompletionMessage { get; set; }
}

public sealed class ApplicationCampaignSummaryDto
{
    public long CampaignId { get; set; }
    public string Kind { get; set; } = ApplicationCampaignKinds.Recruitment;
    public string Title { get; set; } = string.Empty;
    public int TotalResponses { get; set; }
    public int PendingCount { get; set; }
    public int InReviewCount { get; set; }
    public int ApprovedCount { get; set; }
    public int RejectedCount { get; set; }
    public int CompletedCount { get; set; }
    public int WithdrawnCount { get; set; }
    public DateTimeOffset? LastResponseAt { get; set; }
    public List<ApplicationQuestionSummaryDto> Questions { get; set; } = new();
}

public sealed class ApplicationQuestionSummaryDto
{
    public long QuestionId { get; set; }
    public int SortOrder { get; set; }
    public string Title { get; set; } = string.Empty;
    public string QuestionType { get; set; } = string.Empty;
    public bool IsActive { get; set; }
    public int AnsweredCount { get; set; }
    public List<ApplicationAnswerDistributionItemDto> Distribution { get; set; } = new();
    public decimal? Average { get; set; }
    public ApplicationNumberSummaryDto? Number { get; set; }
    public ApplicationTextSummaryDto? Text { get; set; }
}

public sealed class ApplicationAnswerDistributionItemDto
{
    public string Value { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public int Count { get; set; }
    public decimal Percent { get; set; }
}

public sealed class ApplicationNumberSummaryDto
{
    public int Count { get; set; }
    public decimal? Min { get; set; }
    public decimal? Max { get; set; }
    public decimal? Average { get; set; }
    public decimal? Median { get; set; }
}

public sealed class ApplicationTextSummaryDto
{
    public int Count { get; set; }
    public List<ApplicationTextResponseDto> Responses { get; set; } = new();
}

public sealed class ApplicationTextResponseDto
{
    public long ApplicationId { get; set; }
    public long TelegramId { get; set; }
    public string? TelegramUsername { get; set; }
    public long? UserId { get; set; }
    public string? Username { get; set; }
    public string Value { get; set; } = string.Empty;
    public DateTimeOffset SubmittedAt { get; set; }
}

