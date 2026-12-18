using Microsoft.EntityFrameworkCore;
using UnderMineApi.DTOs;
using UnderMineApi.Models;
using UnderMineApi.Services;
using Xunit;

namespace UnderMineApi.Tests;

public sealed class ApplicationCampaignTests
{
    [Fact]
    public async Task CreateCloneReorderAndArchive_CampaignLifecycleWorks()
    {
        using var env = new ApplicationTestEnvironment();
        var created = await env.Campaigns.CreateCampaignAsync(new ApplicationCampaignWriteDto
        {
            Slug = "beta-wave-1",
            Title = "Beta wave 1",
            Status = ApplicationCampaignStatuses.Draft,
            GrantsAccess = true,
            MaxApproved = 25,
            AllowResubmitAfterReject = true,
            ResubmitCooldownHours = 24,
            WelcomeMessage = "Welcome"
        }, "admin");

        Assert.Equal("beta-wave-1", created.Slug);
        Assert.Equal(ApplicationCampaignStatuses.Draft, created.Status);

        var first = await env.Campaigns.CreateQuestionAsync(created.Id, new ApplicationQuestionWriteDto
        {
            Title = "Nickname",
            QuestionType = ApplicationQuestionTypes.Text,
            IsRequired = true,
            Config = new ApplicationQuestionConfigDto { MinLength = 2, MaxLength = 32 }
        }, "admin");
        var second = await env.Campaigns.CreateQuestionAsync(created.Id, new ApplicationQuestionWriteDto
        {
            Title = "Why us?",
            QuestionType = ApplicationQuestionTypes.MultiChoice,
            IsRequired = false,
            Config = new ApplicationQuestionConfigDto
            {
                MinSelected = 1,
                MaxSelected = 2,
                Options = new List<ApplicationQuestionOptionDto>
                {
                    new() { Value = "fun", Label = "Fun" },
                    new() { Value = "friends", Label = "Friends" },
                    new() { Value = "content", Label = "Content" }
                }
            }
        }, "admin");

        var reordered = await env.Campaigns.ReorderQuestionsAsync(
            created.Id,
            new ApplicationQuestionsReorderDto { QuestionIds = new() { second.Id, first.Id } },
            "admin");
        Assert.Equal(new[] { second.Id, first.Id }, reordered.Select(q => q.Id).ToArray());
        Assert.Equal(new[] { 0, 1 }, reordered.Select(q => q.SortOrder).ToArray());

        var opened = await env.Campaigns.SetStatusAsync(
            created.Id, ApplicationCampaignStatuses.Open, "admin");
        Assert.Equal(ApplicationCampaignStatuses.Open, opened!.Status);

        var clone = await env.Campaigns.CloneCampaignAsync(created.Id, "admin");
        Assert.Equal(ApplicationCampaignStatuses.Draft, clone.Status);
        Assert.Equal("beta-wave-1-copy", clone.Slug);
        Assert.Equal(2, clone.Questions!.Count);

        var archived = await env.Campaigns.SetStatusAsync(
            created.Id, ApplicationCampaignStatuses.Archived, "admin");
        Assert.Equal(ApplicationCampaignStatuses.Archived, archived!.Status);

        await Assert.ThrowsAsync<ApplicationOperationException>(() =>
            env.Campaigns.UpdateCampaignAsync(created.Id, new ApplicationCampaignWriteDto
            {
                Slug = created.Slug,
                Title = "Changed"
            }, "admin"));

        var audits = await env.Context.AdminAudits.AsNoTracking()
            .Where(a => a.TargetType == "application_campaign" || a.TargetType == "application_question")
            .ToListAsync();
        Assert.Contains(audits, a => a.Action == "clone_application_campaign");
        Assert.Contains(audits, a => a.Action == "set_application_campaign_status");
    }

    [Fact]
    public async Task Validation_RejectsDuplicateSlugBadConfigAndOpeningEmptyCampaign()
    {
        using var env = new ApplicationTestEnvironment();
        await env.SeedCampaignAsync(slug: "existing", status: ApplicationCampaignStatuses.Draft);

        var duplicate = await Assert.ThrowsAsync<ApplicationOperationException>(() =>
            env.Campaigns.CreateCampaignAsync(new ApplicationCampaignWriteDto
            {
                Slug = "existing",
                Title = "Duplicate"
            }, "admin"));
        Assert.Equal("CAMPAIGN_SLUG_TAKEN", duplicate.ErrorCode);

        var emptyOpen = await Assert.ThrowsAsync<ApplicationOperationException>(() =>
            env.Campaigns.CreateCampaignAsync(new ApplicationCampaignWriteDto
            {
                Slug = "empty-open",
                Title = "Empty",
                Status = ApplicationCampaignStatuses.Open
            }, "admin"));
        Assert.Equal("APPLICATION_VALIDATION_FAILED", emptyOpen.ErrorCode);

        var draft = await env.Campaigns.CreateCampaignAsync(new ApplicationCampaignWriteDto
        {
            Slug = "draft-campaign",
            Title = "Draft"
        }, "admin");

        var invalidConfig = await Assert.ThrowsAsync<ApplicationOperationException>(() =>
            env.Campaigns.CreateQuestionAsync(draft.Id, new ApplicationQuestionWriteDto
            {
                Title = "Choice",
                QuestionType = ApplicationQuestionTypes.SingleChoice,
                Config = new ApplicationQuestionConfigDto { Options = new List<ApplicationQuestionOptionDto>() }
            }, "admin"));
        Assert.Equal("APPLICATION_VALIDATION_FAILED", invalidConfig.ErrorCode);

        await env.Campaigns.CreateQuestionAsync(draft.Id, new ApplicationQuestionWriteDto
        {
            Title = "Confirm",
            QuestionType = ApplicationQuestionTypes.Confirm,
            IsRequired = true
        }, "admin");
        await env.Campaigns.SetStatusAsync(draft.Id, ApplicationCampaignStatuses.Open, "admin");

        var delete = await Assert.ThrowsAsync<ApplicationOperationException>(() =>
            env.Campaigns.DeleteCampaignAsync(draft.Id, "admin"));
        Assert.Equal("CAMPAIGN_NOT_DELETABLE", delete.ErrorCode);
    }

    [Fact]
    public async Task DeleteQuestion_WithoutAnswersHardDeletesAndAuditsDelete()
    {
        using var env = new ApplicationTestEnvironment();
        var campaign = await env.SeedCampaignAsync(status: ApplicationCampaignStatuses.Draft);
        var keep = await env.SeedQuestionAsync(campaign, "Keep", ApplicationQuestionTypes.Text, "{}", sortOrder: 0);
        var question = await env.SeedQuestionAsync(campaign, "Remove me", ApplicationQuestionTypes.Text, "{}", sortOrder: 1);

        var deleted = await env.Campaigns.DeleteQuestionAsync(campaign.Id, question.Id, "admin");

        Assert.NotNull(deleted);
        Assert.Equal(question.Id, deleted.Id);
        Assert.True(deleted.Deleted);
        Assert.False(deleted.Deactivated);
        Assert.False(deleted.HasAnswers);
        Assert.False(await env.Context.ApplicationQuestions.AsNoTracking().AnyAsync(q => q.Id == question.Id));
        Assert.True(await env.Context.ApplicationQuestions.AsNoTracking().AnyAsync(q => q.Id == keep.Id));

        var audit = await env.Context.AdminAudits.AsNoTracking()
            .SingleAsync(a => a.Action == "delete_application_question" && a.TargetId == question.Id);
        Assert.Equal("application_question", audit.TargetType);
        Assert.Contains("hasAnswers=false", audit.Details ?? string.Empty);
    }

    [Fact]
    public async Task DeleteQuestion_WithAnswersDeactivatesAndPreservesSnapshot()
    {
        using var env = new ApplicationTestEnvironment();
        var campaign = await env.SeedCampaignAsync(status: ApplicationCampaignStatuses.Draft);
        var question = await env.SeedQuestionAsync(campaign, "Q1", ApplicationQuestionTypes.Text, "{}");

        var app = new RecruitmentApplication
        {
            CampaignId = campaign.Id,
            TelegramId = 1001,
            Status = ApplicationStatuses.Pending,
            CreatedAt = DateTimeOffset.UtcNow
        };
        env.Context.RecruitmentApplications.Add(app);
        await env.Context.SaveChangesAsync();
        env.Context.ApplicationAnswers.Add(new ApplicationAnswer
        {
            ApplicationId = app.Id,
            QuestionId = question.Id,
            SortOrder = 0,
            QuestionTitleSnapshot = "Q1",
            AnswerText = "secret answer",
            AnswerJson = "\"secret answer\""
        });
        await env.Context.SaveChangesAsync();

        var deleted = await env.Campaigns.DeleteQuestionAsync(campaign.Id, question.Id, "admin");
        Assert.NotNull(deleted);
        Assert.False(deleted.Deleted);
        Assert.True(deleted.Deactivated);
        Assert.True(deleted.HasAnswers);

        var stored = await env.Context.ApplicationQuestions.AsNoTracking()
            .SingleAsync(q => q.Id == question.Id);
        Assert.False(stored.IsActive);
        var answer = await env.Context.ApplicationAnswers.AsNoTracking().SingleAsync();
        Assert.Equal(question.Id, answer.QuestionId);
        Assert.Equal("secret answer", answer.AnswerText);

        var details = await env.Campaigns.GetCampaignAsync(campaign.Id);
        var dto = Assert.Single(details!.Questions!);
        Assert.False(dto.IsActive);
        Assert.Equal(1, dto.AnswerCount);
        Assert.True(dto.HasAnswers);

        var restored = await env.Campaigns.RestoreQuestionAsync(campaign.Id, question.Id, "admin");
        Assert.NotNull(restored);
        Assert.True(restored.IsActive);
        Assert.True(restored.HasAnswers);
        var audit = await env.Context.AdminAudits.AsNoTracking()
            .SingleAsync(a => a.Action == "restore_application_question" && a.TargetId == question.Id);
        Assert.Equal("application_question", audit.TargetType);
    }
}
