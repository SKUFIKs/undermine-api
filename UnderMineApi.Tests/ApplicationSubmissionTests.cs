using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using UnderMineApi.Controllers;
using UnderMineApi.DTOs;
using UnderMineApi.Models;
using UnderMineApi.Services;
using Xunit;

namespace UnderMineApi.Tests;

public sealed class ApplicationSubmissionTests
{
    [Fact]
    public async Task Submit_ValidatesAllQuestionTypesAndQueuesTeamNotification()
    {
        using var env = new ApplicationTestEnvironment();
        var user = await env.SeedUserAsync("player", telegramId: 501);
        var campaign = await env.SeedCampaignAsync(
            slug: "full-beta",
            grantsAccess: true,
            requireLinkedAccount: true);

        var text = await env.SeedQuestionAsync(
            campaign, "About", ApplicationQuestionTypes.Text,
            ApplicationTestEnvironment.Config(new { minLength = 2, maxLength = 20 }), sortOrder: 0);
        var number = await env.SeedQuestionAsync(
            campaign, "Age", ApplicationQuestionTypes.Number,
            ApplicationTestEnvironment.Config(new { min = 10, max = 100, integerOnly = true }), sortOrder: 1);
        var single = await env.SeedQuestionAsync(
            campaign, "Platform", ApplicationQuestionTypes.SingleChoice,
            ApplicationTestEnvironment.Config(new
            {
                options = new[]
                {
                    new { value = "pc", label = "PC" },
                    new { value = "mac", label = "Mac" }
                }
            }), sortOrder: 2);
        var multi = await env.SeedQuestionAsync(
            campaign, "Interests", ApplicationQuestionTypes.MultiChoice,
            ApplicationTestEnvironment.Config(new
            {
                minSelected = 1,
                maxSelected = 2,
                options = new[]
                {
                    new { value = "mods", label = "Mods" },
                    new { value = "builds", label = "Builds" },
                    new { value = "events", label = "Events" }
                }
            }), sortOrder: 3);
        var confirm = await env.SeedQuestionAsync(
            campaign, "Rules", ApplicationQuestionTypes.Confirm, "{}", sortOrder: 4);

        var result = await env.Applications.SubmitAsync(new TelegramApplicationSubmitDto
        {
            TelegramId = 501,
            TelegramUsername = "@player",
            CampaignId = campaign.Id,
            Answers = new()
            {
                new() { QuestionId = text.Id, Value = JsonSerializer.SerializeToElement("secret-answer") },
                new() { QuestionId = number.Id, Value = JsonSerializer.SerializeToElement(21) },
                new() { QuestionId = single.Id, Value = JsonSerializer.SerializeToElement("pc") },
                new() { QuestionId = multi.Id, Value = JsonSerializer.SerializeToElement(new[] { "mods", "builds" }) },
                new() { QuestionId = confirm.Id, Value = JsonSerializer.SerializeToElement(true) }
            }
        });

        Assert.Equal(ApplicationStatuses.Pending, result.Status);
        var stored = await env.Context.RecruitmentApplications
            .Include(a => a.Answers)
            .SingleAsync(a => a.Id == result.ApplicationId);
        Assert.Equal(user.Id, stored.UserId);
        Assert.Equal("player", stored.TelegramUsername);
        Assert.Equal(5, stored.Answers.Count);
        Assert.Equal("PC", stored.Answers.Single(a => a.QuestionId == single.Id).AnswerText);
        Assert.Equal("Mods, Builds", stored.Answers.Single(a => a.QuestionId == multi.Id).AnswerText);
        Assert.Equal("21", stored.Answers.Single(a => a.QuestionId == number.Id).AnswerText);
        Assert.Equal("true", stored.Answers.Single(a => a.QuestionId == confirm.Id).AnswerText);
        Assert.All(stored.Answers, a => Assert.False(string.IsNullOrWhiteSpace(a.QuestionTitleSnapshot)));

        var notification = await env.Context.TelegramNotifications
            .SingleAsync(n => n.EventType == TelegramNotificationEventTypes.ApplicationSubmitted);
        Assert.Equal(900001, notification.ChatId);
        using var payload = JsonDocument.Parse(notification.PayloadJson);
        Assert.Equal(result.ApplicationId, payload.RootElement.GetProperty("applicationId").GetInt64());
        Assert.Equal("player", payload.RootElement.GetProperty("username").GetString());
        Assert.DoesNotContain("secret-answer", notification.PayloadJson, StringComparison.Ordinal);

        var audit = await env.Context.AdminAudits
            .SingleAsync(a => a.Action == "submit_application");
        Assert.DoesNotContain("secret-answer", audit.Details ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Submit_RejectsInvalidAnswersInactiveQuestionsAndMissingRequired()
    {
        using var env = new ApplicationTestEnvironment();
        var campaign = await env.SeedCampaignAsync();
        var choice = await env.SeedQuestionAsync(
            campaign, "Choice", ApplicationQuestionTypes.SingleChoice,
            ApplicationTestEnvironment.Config(new
            {
                options = new[] { new { value = "a", label = "A" } }
            }));
        var inactive = await env.SeedQuestionAsync(
            campaign, "Old", ApplicationQuestionTypes.Text, "{}", sortOrder: 1, active: false);

        var missing = await Assert.ThrowsAsync<ApplicationOperationException>(() =>
            env.Applications.SubmitAsync(new TelegramApplicationSubmitDto
            {
                TelegramId = 11,
                CampaignId = campaign.Id,
                Answers = new()
            }));
        Assert.Equal("APPLICATION_VALIDATION_FAILED", missing.ErrorCode);

        var badOption = await Assert.ThrowsAsync<ApplicationOperationException>(() =>
            env.Applications.SubmitAsync(new TelegramApplicationSubmitDto
            {
                TelegramId = 11,
                CampaignId = campaign.Id,
                Answers = new()
                {
                    new() { QuestionId = choice.Id, Value = JsonSerializer.SerializeToElement("nope") }
                }
            }));
        Assert.Equal("APPLICATION_VALIDATION_FAILED", badOption.ErrorCode);

        var inactiveAnswer = await Assert.ThrowsAsync<ApplicationOperationException>(() =>
            env.Applications.SubmitAsync(new TelegramApplicationSubmitDto
            {
                TelegramId = 11,
                CampaignId = campaign.Id,
                Answers = new()
                {
                    new() { QuestionId = choice.Id, Value = JsonSerializer.SerializeToElement("a") },
                    new() { QuestionId = inactive.Id, Value = JsonSerializer.SerializeToElement("old") }
                }
            }));
        Assert.Equal("APPLICATION_VALIDATION_FAILED", inactiveAnswer.ErrorCode);

        Assert.Empty(await env.Context.RecruitmentApplications.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task Lifecycle_EnforcesActiveApprovedWithdrawnResubmitAndCooldownRules()
    {
        using var env = new ApplicationTestEnvironment();
        var campaign = await env.SeedCampaignAsync(
            slug: "resubmit",
            allowResubmitAfterReject: true,
            resubmitCooldownHours: 24);
        var q = await env.SeedQuestionAsync(campaign, "Q", ApplicationQuestionTypes.Text, "{}");

        TelegramApplicationSubmitDto Request() => new()
        {
            TelegramId = 77,
            CampaignId = campaign.Id,
            Answers = new() { new() { QuestionId = q.Id, Value = JsonSerializer.SerializeToElement("ok") } }
        };

        var first = await env.Applications.SubmitAsync(Request());
        var duplicate = await Assert.ThrowsAsync<ApplicationOperationException>(() =>
            env.Applications.SubmitAsync(Request()));
        Assert.Equal("APPLICATION_ALREADY_ACTIVE", duplicate.ErrorCode);

        var withdrawn = await env.Applications.WithdrawAsync(first.ApplicationId, 77);
        Assert.Equal(ApplicationStatuses.Withdrawn, withdrawn!.Status);

        var second = await env.Applications.SubmitAsync(Request());
        Assert.NotEqual(first.ApplicationId, second.ApplicationId);

        var rejected = await env.Applications.DecideAsync(second.ApplicationId, new ApplicationDecisionDto
        {
            Decision = "rejected",
            Comment = "Needs more detail"
        }, "admin_reviewer");
        Assert.Equal(ApplicationStatuses.Rejected, rejected!.Status);

        var cooldown = await Assert.ThrowsAsync<ApplicationOperationException>(() =>
            env.Applications.SubmitAsync(Request()));
        Assert.Equal("RESUBMIT_COOLDOWN", cooldown.ErrorCode);

        var app = await env.Context.RecruitmentApplications.SingleAsync(a => a.Id == second.ApplicationId);
        app.ReviewedAt = DateTimeOffset.UtcNow.AddHours(-25);
        await env.Context.SaveChangesAsync();

        var third = await env.Applications.SubmitAsync(Request());
        var approved = await env.Applications.DecideAsync(third.ApplicationId, new ApplicationDecisionDto
        {
            Decision = "approved",
            Comment = "Welcome"
        }, "admin_reviewer");
        Assert.Equal(ApplicationStatuses.Approved, approved!.Status);
        Assert.NotNull(approved.GrantId);

        var alreadyApproved = await Assert.ThrowsAsync<ApplicationOperationException>(() =>
            env.Applications.SubmitAsync(Request()));
        Assert.Equal("APPLICATION_ALREADY_APPROVED", alreadyApproved.ErrorCode);

        var grant = await env.Context.AccessGrants.SingleAsync(g => g.Id == approved.GrantId);
        Assert.Equal(AccessGrantSourceTypes.Campaign, grant.SourceType);
        Assert.Equal(third.ApplicationId, grant.ApplicationId);
        Assert.Equal(77, grant.TelegramId);
        Assert.Null(grant.RevokedAt);
    }

    [Fact]
    public async Task Rejection_DisallowedAndRequireLinkedAccountAreEnforced()
    {
        using var env = new ApplicationTestEnvironment();
        var campaign = await env.SeedCampaignAsync(
            slug: "linked",
            requireLinkedAccount: true,
            allowResubmitAfterReject: false);
        var q = await env.SeedQuestionAsync(campaign, "Q", ApplicationQuestionTypes.Text, "{}");
        var request = new TelegramApplicationSubmitDto
        {
            TelegramId = 88,
            CampaignId = campaign.Id,
            Answers = new() { new() { QuestionId = q.Id, Value = JsonSerializer.SerializeToElement("ok") } }
        };

        var notLinked = await Assert.ThrowsAsync<ApplicationOperationException>(() =>
            env.Applications.SubmitAsync(request));
        Assert.Equal("ACCOUNT_NOT_LINKED", notLinked.ErrorCode);

        await env.SeedUserAsync("linked_user", telegramId: 88);
        var submitted = await env.Applications.SubmitAsync(request);
        await env.Applications.DecideAsync(submitted.ApplicationId, new ApplicationDecisionDto
        {
            Decision = "rejected",
            Comment = "No"
        }, "admin");

        var noResubmit = await Assert.ThrowsAsync<ApplicationOperationException>(() =>
            env.Applications.SubmitAsync(request));
        Assert.Equal("RESUBMIT_NOT_ALLOWED", noResubmit.ErrorCode);
    }

    [Fact]
    public async Task MaxApproved_IsCheckedOnSubmissionAndDecision()
    {
        using var env = new ApplicationTestEnvironment();
        var campaign = await env.SeedCampaignAsync(slug: "limited", maxApproved: 1);
        var q = await env.SeedQuestionAsync(campaign, "Q", ApplicationQuestionTypes.Text, "{}");

        async Task<long> Submit(long telegramId) =>
            (await env.Applications.SubmitAsync(new TelegramApplicationSubmitDto
            {
                TelegramId = telegramId,
                CampaignId = campaign.Id,
                Answers = new() { new() { QuestionId = q.Id, Value = JsonSerializer.SerializeToElement("ok") } }
            })).ApplicationId;

        var first = await Submit(1);
        var second = await Submit(2);
        await env.Applications.DecideAsync(first, new ApplicationDecisionDto { Decision = "approved" }, "admin");

        var overLimit = await Assert.ThrowsAsync<ApplicationOperationException>(() =>
            env.Applications.DecideAsync(second, new ApplicationDecisionDto { Decision = "approved" }, "admin"));
        Assert.Equal("APPLICATION_LIMIT_REACHED", overLimit.ErrorCode);

        var submitBlocked = await Assert.ThrowsAsync<ApplicationOperationException>(() => Submit(3));
        Assert.Equal("APPLICATION_LIMIT_REACHED", submitBlocked.ErrorCode);
    }

    [Fact]
    public async Task Decision_QueuesExactPayloadsWritesAuditWithoutSecrets_AndNoteDoesNotChangeStatus()
    {
        using var env = new ApplicationTestEnvironment();
        var campaign = await env.SeedCampaignAsync(
            slug: "payload",
            grantsAccess: true,
            allowResubmitAfterReject: true,
            resubmitCooldownHours: 12);
        campaign.ApprovedMessage = "Approved text";
        campaign.RejectedMessage = "Rejected text";
        await env.Context.SaveChangesAsync();
        var q = await env.SeedQuestionAsync(campaign, "Q", ApplicationQuestionTypes.Text, "{}");

        var approvedId = (await env.Applications.SubmitAsync(new TelegramApplicationSubmitDto
        {
            TelegramId = 301,
            CampaignId = campaign.Id,
            Answers = new() { new() { QuestionId = q.Id, Value = JsonSerializer.SerializeToElement("answer-secret") } }
        })).ApplicationId;
        await env.Applications.UpdateNoteAsync(
            approvedId,
            new ApplicationNoteUpdateDto { AdminNote = "private-note-secret" },
            "moderator");
        await env.Applications.DecideAsync(approvedId, new ApplicationDecisionDto
        {
            Decision = "approved",
            Comment = "decision-secret"
        }, "moderator");

        var approvedRow = await env.Context.RecruitmentApplications.SingleAsync(a => a.Id == approvedId);
        Assert.Equal(ApplicationStatuses.Approved, approvedRow.Status);
        Assert.Equal("private-note-secret", approvedRow.AdminNote);

        var approvedNotification = await env.Context.TelegramNotifications
            .SingleAsync(n => n.EventType == TelegramNotificationEventTypes.ApplicationApproved);
        using (var payload = JsonDocument.Parse(approvedNotification.PayloadJson))
        {
            var root = payload.RootElement;
            Assert.Equal(approvedId, root.GetProperty("applicationId").GetInt64());
            Assert.Equal(campaign.Id, root.GetProperty("campaignId").GetInt64());
            Assert.Equal(campaign.Title, root.GetProperty("campaignTitle").GetString());
            Assert.True(root.GetProperty("grantsAccess").GetBoolean());
            Assert.Equal("Approved text", root.GetProperty("approvedMessage").GetString());
        }

        var rejectedId = (await env.Applications.SubmitAsync(new TelegramApplicationSubmitDto
        {
            TelegramId = 302,
            CampaignId = campaign.Id,
            Answers = new() { new() { QuestionId = q.Id, Value = JsonSerializer.SerializeToElement("answer-secret") } }
        })).ApplicationId;
        await env.Applications.DecideAsync(rejectedId, new ApplicationDecisionDto
        {
            Decision = "rejected",
            Comment = "Need details"
        }, "moderator");
        var rejectedNotification = await env.Context.TelegramNotifications
            .SingleAsync(n => n.EventType == TelegramNotificationEventTypes.ApplicationRejected);
        using (var payload = JsonDocument.Parse(rejectedNotification.PayloadJson))
        {
            var root = payload.RootElement;
            Assert.Equal(rejectedId, root.GetProperty("applicationId").GetInt64());
            Assert.Equal("Rejected text", root.GetProperty("rejectedMessage").GetString());
            Assert.Equal("Need details", root.GetProperty("decisionComment").GetString());
            Assert.True(root.GetProperty("allowResubmit").GetBoolean());
            Assert.Equal(12, root.GetProperty("resubmitCooldownHours").GetInt32());
        }

        var audits = await env.Context.AdminAudits.AsNoTracking().ToListAsync();
        var combined = string.Join("|", audits.Select(a => a.Details ?? string.Empty));
        Assert.DoesNotContain("private-note-secret", combined, StringComparison.Ordinal);
        Assert.DoesNotContain("decision-secret", combined, StringComparison.Ordinal);
        Assert.DoesNotContain("answer-secret", combined, StringComparison.Ordinal);
        Assert.DoesNotContain("Need details", combined, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExportCsv_StartsWithUtf8BomAndNeutralizesFormulaPrefixes()
    {
        using var env = new ApplicationTestEnvironment();
        var campaign = await env.SeedCampaignAsync();
        var q = await env.SeedQuestionAsync(campaign, "Q", ApplicationQuestionTypes.Text, "{}");
        await env.Applications.SubmitAsync(new TelegramApplicationSubmitDto
        {
            TelegramId = 1,
            TelegramUsername = "=cmd|test",
            CampaignId = campaign.Id,
            Answers = new() { new() { QuestionId = q.Id, Value = JsonSerializer.SerializeToElement("=1+1") } }
        });

        var bytes = await env.Applications.ExportCsvAsync(null, null, null, null, null);
        Assert.True(bytes.Length > 3);
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes.Take(3).ToArray());
        var text = Encoding.UTF8.GetString(bytes.Skip(3).ToArray());
        Assert.Contains("\"'=cmd|test\"", text, StringComparison.Ordinal);
        Assert.Contains("Q: =1+1", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InternalEndpoints_OpenCampaignSubmitAndWithdraw()
    {
        using var env = new ApplicationTestEnvironment();
        var campaign = await env.SeedCampaignAsync(slug: "internal-api");
        var q = await env.SeedQuestionAsync(campaign, "Q", ApplicationQuestionTypes.Text, "{}");
        var controller = new InternalTelegramApplicationsController(env.Applications);

        var open = await controller.GetOpen(123, CancellationToken.None);
        var openPayload = Assert.IsType<TelegramOpenCampaignsDto>(
            Assert.IsType<OkObjectResult>(open).Value);
        Assert.Single(openPayload.Campaigns);
        Assert.True(openPayload.Campaigns[0].CanApply);

        var detail = await controller.GetCampaign(campaign.Id, 123, CancellationToken.None);
        var detailPayload = Assert.IsType<TelegramApplicationCampaignDto>(
            Assert.IsType<OkObjectResult>(detail).Value);
        Assert.Single(detailPayload.Questions);

        var submittedResult = await controller.Submit(new TelegramApplicationSubmitDto
        {
            TelegramId = 123,
            CampaignId = campaign.Id,
            Answers = new() { new() { QuestionId = q.Id, Value = JsonSerializer.SerializeToElement("answer") } }
        }, CancellationToken.None);
        var submitted = Assert.IsType<TelegramApplicationSubmitResponseDto>(
            Assert.IsType<OkObjectResult>(submittedResult).Value);
        Assert.Equal(ApplicationStatuses.Pending, submitted.Status);

        var withdrawnResult = await controller.Withdraw(
            submitted.ApplicationId,
            new TelegramApplicationWithdrawDto { TelegramId = 123 },
            CancellationToken.None);
        var withdrawn = Assert.IsType<TelegramApplicationSubmitResponseDto>(
            Assert.IsType<OkObjectResult>(withdrawnResult).Value);
        Assert.Equal(ApplicationStatuses.Withdrawn, withdrawn.Status);
    }

    [Fact]
    public async Task InternalCampaignDtos_ExposeAccessMetadataAndCurrentApplication()
    {
        using var env = new ApplicationTestEnvironment();
        var campaign = await env.SeedCampaignAsync(
            slug: "contract-v11",
            grantsAccess: true,
            maxApproved: 5,
            allowResubmitAfterReject: true);
        await env.SeedQuestionAsync(campaign, "Q", ApplicationQuestionTypes.Text, "{}");
        var reviewedAt = DateTimeOffset.UtcNow.AddHours(-2);

        env.Context.RecruitmentApplications.AddRange(
            new RecruitmentApplication
            {
                CampaignId = campaign.Id,
                TelegramId = 9001,
                Status = ApplicationStatuses.Approved,
                CreatedAt = reviewedAt,
                ReviewedAt = reviewedAt,
                DecisionComment = "approved-comment"
            },
            new RecruitmentApplication
            {
                CampaignId = campaign.Id,
                TelegramId = 9002,
                Status = ApplicationStatuses.Approved,
                CreatedAt = reviewedAt,
                ReviewedAt = reviewedAt
            },
            new RecruitmentApplication
            {
                CampaignId = campaign.Id,
                TelegramId = 123,
                Status = ApplicationStatuses.Rejected,
                CreatedAt = reviewedAt.AddHours(-1),
                ReviewedAt = reviewedAt,
                DecisionComment = "needs detail"
            });
        await env.Context.SaveChangesAsync();

        var open = await env.Applications.GetOpenCampaignsAsync(123);
        var item = Assert.Single(open.Campaigns);
        Assert.True(item.GrantsAccess);
        Assert.Equal(5, item.MaxApproved);
        Assert.Equal(2, item.ApprovedCount);
        Assert.True(item.CanApply);
        Assert.Null(item.ActiveApplicationId);
        Assert.Null(item.ActiveApplicationStatus);
        Assert.Null(item.CooldownEndsAt);
        Assert.NotNull(item.CurrentApplication);
        Assert.Equal(ApplicationStatuses.Rejected, item.CurrentApplication!.Status);
        Assert.Equal("needs detail", item.CurrentApplication.DecisionComment);
        Assert.Equal(reviewedAt, item.CurrentApplication.ReviewedAt);

        var details = await env.Applications.GetCampaignForTelegramAsync(campaign.Id, 123);
        Assert.NotNull(details);
        Assert.True(details!.Availability.GrantsAccess);
        Assert.Equal(5, details.Availability.MaxApproved);
        Assert.Equal(2, details.Availability.ApprovedCount);
        Assert.Equal("needs detail", details.Availability.CurrentApplication!.DecisionComment);

        var approved = await env.Applications.GetOpenCampaignsAsync(9001);
        var approvedItem = Assert.Single(approved.Campaigns);
        Assert.False(approvedItem.CanApply);
        Assert.Equal("APPLICATION_ALREADY_APPROVED", approvedItem.BlockedReason);
        Assert.Equal("approved-comment", approvedItem.CurrentApplication!.DecisionComment);

        var active = new RecruitmentApplication
        {
            CampaignId = campaign.Id,
            TelegramId = 124,
            Status = ApplicationStatuses.InReview,
            CreatedAt = DateTimeOffset.UtcNow
        };
        env.Context.RecruitmentApplications.Add(active);
        await env.Context.SaveChangesAsync();

        var activeOpen = await env.Applications.GetOpenCampaignsAsync(124);
        var activeItem = Assert.Single(activeOpen.Campaigns);
        Assert.False(activeItem.CanApply);
        Assert.Equal("APPLICATION_ALREADY_ACTIVE", activeItem.BlockedReason);
        Assert.Equal(active.Id, activeItem.ActiveApplicationId);
        Assert.Equal(ApplicationStatuses.InReview, activeItem.ActiveApplicationStatus);
        Assert.Equal(active.Id, activeItem.CurrentApplication!.Id);
        Assert.Equal(ApplicationStatuses.InReview, activeItem.CurrentApplication.Status);
    }
}
