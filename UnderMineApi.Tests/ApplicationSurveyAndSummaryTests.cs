using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using UnderMineApi.DTOs;
using UnderMineApi.Models;
using UnderMineApi.Services;
using UnderMineApi.Services.Telegram;
using Xunit;

namespace UnderMineApi.Tests;

public sealed class ApplicationSurveyAndSummaryTests
{
    [Fact]
    public async Task SurveyCampaign_RatingValidation_SubmitCompleted_NoGrantNoAdminOutbox_AndNoRepeat()
    {
        using var env = new ApplicationTestEnvironment();
        var campaign = await env.Campaigns.CreateCampaignAsync(new ApplicationCampaignWriteDto
        {
            Slug = "survey-season-1",
            Title = "Survey season 1",
            Kind = ApplicationCampaignKinds.Survey,
            Status = ApplicationCampaignStatuses.Draft,
            CompletionMessage = "Спасибо за отзыв!",
            GrantsAccess = true,
            MaxApproved = 2,
            AllowResubmitAfterReject = true,
            ResubmitCooldownHours = 24
        }, "admin");

        Assert.Equal(ApplicationCampaignKinds.Survey, campaign.Kind);
        Assert.Equal("Спасибо за отзыв!", campaign.CompletionMessage);
        Assert.False(campaign.GrantsAccess);
        Assert.Null(campaign.MaxApproved);
        Assert.False(campaign.AllowResubmitAfterReject);
        Assert.Equal(0, campaign.ResubmitCooldownHours);

        var rating = await env.Campaigns.CreateQuestionAsync(campaign.Id, new ApplicationQuestionWriteDto
        {
            Title = "Оцени сезон",
            QuestionType = ApplicationQuestionTypes.Rating,
            IsRequired = true,
            Config = new ApplicationQuestionConfigDto
            {
                Min = 1,
                Max = 5,
                MinLabel = "Плохо",
                MaxLabel = "Отлично"
            }
        }, "admin");
        Assert.Equal(ApplicationQuestionTypes.Rating, rating.QuestionType);
        Assert.Equal(5m, rating.Config.Max);
        Assert.Equal("Плохо", rating.Config.MinLabel);

        var invalidConfig = await Assert.ThrowsAsync<ApplicationOperationException>(() =>
            env.Campaigns.CreateQuestionAsync(campaign.Id, new ApplicationQuestionWriteDto
            {
                Title = "Bad scale",
                QuestionType = ApplicationQuestionTypes.Rating,
                Config = new ApplicationQuestionConfigDto { Min = 1, Max = 7 }
            }, "admin"));
        Assert.Equal("APPLICATION_VALIDATION_FAILED", invalidConfig.ErrorCode);

        await env.Campaigns.SetStatusAsync(campaign.Id, ApplicationCampaignStatuses.Open, "admin");

        var invalidAnswer = await Assert.ThrowsAsync<ApplicationOperationException>(() =>
            env.Applications.SubmitAsync(new TelegramApplicationSubmitDto
            {
                TelegramId = 501,
                CampaignId = campaign.Id,
                Answers = new()
                {
                    new()
                    {
                        QuestionId = rating.Id,
                        Value = JsonSerializer.SerializeToElement(6)
                    }
                }
            }));
        Assert.Equal("APPLICATION_VALIDATION_FAILED", invalidAnswer.ErrorCode);

        var result = await env.Applications.SubmitAsync(new TelegramApplicationSubmitDto
        {
            TelegramId = 501,
            TelegramUsername = "@player",
            CampaignId = campaign.Id,
            Answers = new()
            {
                new()
                {
                    QuestionId = rating.Id,
                    Value = JsonSerializer.SerializeToElement(5)
                }
            }
        });
        Assert.Equal(ApplicationStatuses.Completed, result.Status);
        Assert.Equal(ApplicationCampaignKinds.Survey, result.Kind);
        Assert.Equal("Спасибо за отзыв!", result.CompletionMessage);

        var stored = await env.Context.RecruitmentApplications.AsNoTracking()
            .SingleAsync(a => a.Id == result.ApplicationId);
        Assert.Equal(ApplicationStatuses.Completed, stored.Status);
        Assert.Empty(await env.Context.AccessGrants.AsNoTracking().ToListAsync());
        Assert.Empty(await env.Context.TelegramNotifications.AsNoTracking()
            .Where(n => n.EventType == TelegramNotificationEventTypes.ApplicationSubmitted)
            .ToListAsync());
        var audit = await env.Context.AdminAudits.AsNoTracking()
            .SingleAsync(a => a.Action == "submit_survey_response");
        Assert.Contains("kind=survey", audit.Details ?? string.Empty);

        var repeat = await Assert.ThrowsAsync<ApplicationOperationException>(() =>
            env.Applications.SubmitAsync(new TelegramApplicationSubmitDto
            {
                TelegramId = 501,
                CampaignId = campaign.Id,
                Answers = new()
                {
                    new()
                    {
                        QuestionId = rating.Id,
                        Value = JsonSerializer.SerializeToElement(4)
                    }
                }
            }));
        Assert.Equal("APPLICATION_ALREADY_COMPLETED", repeat.ErrorCode);

        var card = await env.Applications.GetCampaignForTelegramAsync(campaign.Id, 501);
        Assert.NotNull(card);
        Assert.Equal(ApplicationCampaignKinds.Survey, card!.Kind);
        Assert.Equal("Спасибо за отзыв!", card.CompletionMessage);
        Assert.False(card.Availability.CanApply);
        Assert.Equal("APPLICATION_ALREADY_COMPLETED", card.Availability.BlockedReason);

        var withdraw = await Assert.ThrowsAsync<ApplicationOperationException>(() =>
            env.Applications.WithdrawAsync(result.ApplicationId, 501));
        Assert.Equal("APPLICATION_INVALID_STATUS", withdraw.ErrorCode);

        var kindChange = await Assert.ThrowsAsync<ApplicationOperationException>(() =>
            env.Campaigns.UpdateCampaignAsync(campaign.Id, new ApplicationCampaignWriteDto
            {
                Slug = campaign.Slug,
                Title = campaign.Title,
                Kind = ApplicationCampaignKinds.Recruitment,
                Status = ApplicationCampaignStatuses.Open
            }, "admin"));
        Assert.Equal("CAMPAIGN_KIND_IMMUTABLE", kindChange.ErrorCode);
    }

    [Fact]
    public async Task SurveyCompleted_HasUniqueDatabaseIndexPerCampaignAndTelegramId()
    {
        using var env = new ApplicationTestEnvironment();
        var campaign = await env.SeedCampaignAsync(
            slug: "survey-index",
            kind: ApplicationCampaignKinds.Survey,
            grantsAccess: false);
        env.Context.RecruitmentApplications.Add(new RecruitmentApplication
        {
            CampaignId = campaign.Id,
            TelegramId = 777,
            Status = ApplicationStatuses.Completed,
            CreatedAt = DateTimeOffset.UtcNow
        });
        await env.Context.SaveChangesAsync();

        env.Context.RecruitmentApplications.Add(new RecruitmentApplication
        {
            CampaignId = campaign.Id,
            TelegramId = 777,
            Status = ApplicationStatuses.Completed,
            CreatedAt = DateTimeOffset.UtcNow
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => env.Context.SaveChangesAsync());
    }

    [Fact]
    public async Task CampaignSummary_ComputesStatsAndExcludesWithdrawnFromQuestionAnalytics()
    {
        using var env = new ApplicationTestEnvironment();
        var campaign = await env.SeedCampaignAsync(
            slug: "summary",
            kind: ApplicationCampaignKinds.Survey,
            grantsAccess: false);
        var rating = await env.SeedQuestionAsync(
            campaign, "Rating", ApplicationQuestionTypes.Rating,
            """{"min":1,"max":5,"minLabel":"Плохо","maxLabel":"Отлично"}""",
            sortOrder: 0);
        var single = await env.SeedQuestionAsync(
            campaign, "Platform", ApplicationQuestionTypes.SingleChoice,
            """{"options":[{"value":"pc","label":"PC"},{"value":"mac","label":"Mac"}]}""",
            sortOrder: 1);
        var multi = await env.SeedQuestionAsync(
            campaign, "Modes", ApplicationQuestionTypes.MultiChoice,
            """{"options":[{"value":"mods","label":"Mods"},{"value":"builds","label":"Builds"},{"value":"events","label":"Events"}],"minSelected":1,"maxSelected":2}""",
            sortOrder: 2);
        var number = await env.SeedQuestionAsync(
            campaign, "Hours", ApplicationQuestionTypes.Number,
            """{"min":0,"max":200}""",
            sortOrder: 3);
        var text = await env.SeedQuestionAsync(
            campaign, "Comment", ApplicationQuestionTypes.Text,
            """{"minLength":1,"maxLength":500}""",
            required: false, sortOrder: 4);

        var baseTime = DateTimeOffset.UtcNow;
        var approved = await SeedApplicationWithAnswersAsync(
            env, campaign, 1, ApplicationStatuses.Approved, baseTime.AddMinutes(-30),
            new Dictionary<long, (string Text, string Json)>
            {
                [rating.Id] = ("5", "5"),
                [single.Id] = ("PC", "\"pc\""),
                [multi.Id] = ("Mods, Builds", "[\"mods\",\"builds\"]"),
                [number.Id] = ("10", "10"),
                [text.Id] = ("one", "\"one\"")
            });
        var pending = await SeedApplicationWithAnswersAsync(
            env, campaign, 2, ApplicationStatuses.Pending, baseTime.AddMinutes(-10),
            new Dictionary<long, (string Text, string Json)>
            {
                [rating.Id] = ("1", "1"),
                [single.Id] = ("Mac", "\"mac\""),
                [multi.Id] = ("Events", "[\"events\"]"),
                [number.Id] = ("30", "30"),
                [text.Id] = ("two", "\"two\"")
            });
        await SeedApplicationWithAnswersAsync(
            env, campaign, 3, ApplicationStatuses.Withdrawn, baseTime.AddMinutes(-5),
            new Dictionary<long, (string Text, string Json)>
            {
                [rating.Id] = ("1", "1"),
                [single.Id] = ("Mac", "\"mac\""),
                [multi.Id] = ("Mods", "[\"mods\"]"),
                [number.Id] = ("999", "999"),
                [text.Id] = ("withdrawn", "\"withdrawn\"")
            });
        env.Context.RecruitmentApplications.Add(new RecruitmentApplication
        {
            CampaignId = campaign.Id,
            TelegramId = 4,
            Status = ApplicationStatuses.Rejected,
            CreatedAt = baseTime.AddMinutes(-20)
        });
        await env.Context.SaveChangesAsync();

        var summary = await env.Applications.GetCampaignSummaryAsync(campaign.Id, textLimit: 1);

        Assert.Equal(4, summary.TotalResponses);
        Assert.Equal(1, summary.PendingCount);
        Assert.Equal(1, summary.ApprovedCount);
        Assert.Equal(1, summary.RejectedCount);
        Assert.Equal(1, summary.WithdrawnCount);
        Assert.Equal(0, summary.CompletedCount);
        Assert.Equal(baseTime.AddMinutes(-5), summary.LastResponseAt);
        Assert.Equal(5, summary.Questions.Count);

        var ratingSummary = summary.Questions[0];
        Assert.Equal(2, ratingSummary.AnsweredCount);
        Assert.Equal(3m, ratingSummary.Average);
        Assert.Equal(1, ratingSummary.Distribution.Single(x => x.Value == "5").Count);
        Assert.Equal(1, ratingSummary.Distribution.Single(x => x.Value == "1").Count);
        Assert.All(
            ratingSummary.Distribution.Where(item => item.Count > 0),
            item => Assert.Equal(50m, item.Percent));
        Assert.Equal(0m, ratingSummary.Distribution.Single(x => x.Value == "3").Percent);

        var singleSummary = summary.Questions[1];
        Assert.Equal(1, singleSummary.Distribution.Single(x => x.Value == "pc").Count);
        Assert.Equal(1, singleSummary.Distribution.Single(x => x.Value == "mac").Count);
        Assert.Equal(50m, singleSummary.Distribution.Single(x => x.Value == "pc").Percent);

        var multiSummary = summary.Questions[2];
        Assert.Equal(1, multiSummary.Distribution.Single(x => x.Value == "mods").Count);
        Assert.Equal(1, multiSummary.Distribution.Single(x => x.Value == "builds").Count);
        Assert.Equal(1, multiSummary.Distribution.Single(x => x.Value == "events").Count);
        Assert.Equal(50m, multiSummary.Distribution.Single(x => x.Value == "mods").Percent);

        var numberSummary = summary.Questions[3].Number!;
        Assert.Equal(2, numberSummary.Count);
        Assert.Equal(10m, numberSummary.Min);
        Assert.Equal(30m, numberSummary.Max);
        Assert.Equal(20m, numberSummary.Average);
        Assert.Equal(20m, numberSummary.Median);

        var textSummary = summary.Questions[4].Text!;
        Assert.Equal(2, textSummary.Count);
        var latest = Assert.Single(textSummary.Responses);
        Assert.Equal("two", latest.Value);
        Assert.Equal(pending.Id, latest.ApplicationId);
        Assert.DoesNotContain(textSummary.Responses, item => item.Value == "withdrawn");
        Assert.Equal(1, approved.TelegramId);
    }

    [Fact]
    public async Task ScheduledAnnouncement_RespectsStartsAt_StampsOnce_AndDoesNotRepeatAfterPause()
    {
        using var env = new ApplicationTestEnvironment();
        var announcements = CreateAnnouncements(env);
        await announcements.SyncChatAsync(new TelegramKnownChatSyncDto
        {
            ChatId = -100500,
            ChatType = "supergroup",
            Title = "News",
            BotStatus = "administrator",
            DefaultThreadId = 42
        });
        var campaigns = new ApplicationCampaignService(
            env.Context,
            env.Audit,
            NullLogger<ApplicationCampaignService>.Instance,
            announcements);

        var created = await campaigns.CreateCampaignAsync(new ApplicationCampaignWriteDto
        {
            Slug = "survey-announce",
            Title = "Survey announce",
            Kind = ApplicationCampaignKinds.Survey,
            Status = ApplicationCampaignStatuses.Draft,
            AnnounceOnOpen = true,
            AnnouncementChatIds = new List<long> { -100500 },
            AnnouncementText = "Опрос открыт",
            StartsAt = DateTimeOffset.UtcNow.AddHours(1)
        }, "admin");
        await campaigns.CreateQuestionAsync(created.Id, new ApplicationQuestionWriteDto
        {
            Title = "Q",
            QuestionType = ApplicationQuestionTypes.Text,
            IsRequired = false
        }, "admin");
        await campaigns.SetStatusAsync(created.Id, ApplicationCampaignStatuses.Open, "admin");

        Assert.Equal(0, await env.Context.TelegramNotifications
            .CountAsync(n => n.EventType == TelegramNotificationEventTypes.ApplicationCampaignAnnounced));
        var scheduled = await env.Context.ApplicationCampaigns.AsNoTracking()
            .SingleAsync(c => c.Id == created.Id);
        Assert.Null(scheduled.AnnouncedAt);

        var pastStart = DateTimeOffset.UtcNow.AddMinutes(-1);
        await env.Context.ApplicationCampaigns
            .Where(c => c.Id == created.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(
                c => c.StartsAt,
                pastStart));

        Assert.Equal(1, await announcements.ProcessDueAnnouncementsAsync());
        Assert.Equal(0, await announcements.ProcessDueAnnouncementsAsync());
        var notification = await env.Context.TelegramNotifications.AsNoTracking()
            .SingleAsync(n => n.EventType == TelegramNotificationEventTypes.ApplicationCampaignAnnounced);
        using (var payload = JsonDocument.Parse(notification.PayloadJson))
        {
            Assert.Equal("survey", payload.RootElement.GetProperty("campaignKind").GetString());
        }
        var announcedAt = (await env.Context.ApplicationCampaigns.AsNoTracking()
            .SingleAsync(c => c.Id == created.Id)).AnnouncedAt;
        Assert.NotNull(announcedAt);

        await campaigns.SetStatusAsync(created.Id, ApplicationCampaignStatuses.Paused, "admin");
        await campaigns.SetStatusAsync(created.Id, ApplicationCampaignStatuses.Open, "admin");
        Assert.Equal(1, await env.Context.TelegramNotifications
            .CountAsync(n => n.EventType == TelegramNotificationEventTypes.ApplicationCampaignAnnounced));
        Assert.Equal(announcedAt, (await env.Context.ApplicationCampaigns.AsNoTracking()
            .SingleAsync(c => c.Id == created.Id)).AnnouncedAt);

        var manual = await announcements.AnnounceCampaignAsync(
            created.Id,
            new ApplicationCampaignAnnounceRequestDto
            {
                ChatIds = new List<long> { -100500 },
                MessageText = "Ручной анонс"
            },
            "admin");
        Assert.Equal(1, manual.Queued);
    }

    [Fact]
    public async Task ScheduledAnnouncement_DisabledNotifications_SkipsWithoutStamp()
    {
        using var env = new ApplicationTestEnvironment(notificationsEnabled: false);
        var announcements = CreateAnnouncements(env);
        var campaign = await env.SeedCampaignAsync(
            slug: "disabled-announce",
            kind: ApplicationCampaignKinds.Survey,
            grantsAccess: false,
            announceOnOpen: true,
            startsAt: DateTimeOffset.UtcNow.AddMinutes(-1));

        Assert.Equal(0, await announcements.ProcessDueAnnouncementsAsync());
        var stored = await env.Context.ApplicationCampaigns.AsNoTracking()
            .SingleAsync(c => c.Id == campaign.Id);
        Assert.Null(stored.AnnouncedAt);
    }

    [Fact]
    public async Task SyncChat_SupportGroupDisablesAnnouncementsOnlyOnCreation()
    {
        using var env = new ApplicationTestEnvironment();
        var service = CreateAnnouncements(env);

        var created = await service.SyncChatAsync(new TelegramKnownChatSyncDto
        {
            ChatId = -100999,
            ChatType = "supergroup",
            Title = "Support",
            BotStatus = "administrator",
            IsSupportGroup = true
        });
        Assert.False(created.IsAnnouncementEnabled);

        var enabledByAdmin = await service.SyncChatAsync(new TelegramKnownChatSyncDto
        {
            ChatId = -100999,
            ChatType = "supergroup",
            Title = "Support",
            BotStatus = "administrator",
            IsSupportGroup = true,
            IsAnnouncementEnabled = true
        });
        Assert.True(enabledByAdmin.IsAnnouncementEnabled);

        var preserved = await service.SyncChatAsync(new TelegramKnownChatSyncDto
        {
            ChatId = -100999,
            ChatType = "supergroup",
            Title = "Support",
            BotStatus = "administrator",
            IsSupportGroup = true
        });
        Assert.True(preserved.IsAnnouncementEnabled);
    }

    [Fact]
    public async Task CloneSurvey_PreservesKindAndCompletion_AndClearsAnnouncedAt()
    {
        using var env = new ApplicationTestEnvironment();
        var source = await env.SeedCampaignAsync(
            slug: "survey-clone",
            kind: ApplicationCampaignKinds.Survey,
            grantsAccess: false,
            completionMessage: "Готово",
            announcedAt: DateTimeOffset.UtcNow);
        await env.SeedQuestionAsync(
            source, "Rating", ApplicationQuestionTypes.Rating,
            """{"min":1,"max":10}""");

        var clone = await env.Campaigns.CloneCampaignAsync(source.Id, "admin");

        Assert.Equal(ApplicationCampaignKinds.Survey, clone.Kind);
        Assert.Equal("Готово", clone.CompletionMessage);
        Assert.Null(clone.AnnouncedAt);
        var clonedQuestion = Assert.Single(clone.Questions!);
        Assert.Equal(ApplicationQuestionTypes.Rating, clonedQuestion.QuestionType);
    }

    [Fact]
    public async Task DeleteCampaign_RemovesResponsesAnswersQuestionsAndRevokesCampaignGrants()
    {
        using var env = new ApplicationTestEnvironment();
        var campaign = await env.Campaigns.CreateCampaignAsync(new ApplicationCampaignWriteDto
        {
            Slug = "delete-with-data",
            Title = "Delete with data",
            Kind = ApplicationCampaignKinds.Recruitment,
            Status = ApplicationCampaignStatuses.Draft,
            Permissions = new List<string> { UserPermissions.DownloadLauncher }
        }, "admin");
        var question = await env.Campaigns.CreateQuestionAsync(campaign.Id, new ApplicationQuestionWriteDto
        {
            Title = "Q",
            QuestionType = ApplicationQuestionTypes.Text,
            IsRequired = true
        }, "admin");
        await env.Campaigns.SetStatusAsync(campaign.Id, ApplicationCampaignStatuses.Open, "admin");

        var submitted = await env.Applications.SubmitAsync(new TelegramApplicationSubmitDto
        {
            TelegramId = 1001,
            CampaignId = campaign.Id,
            Answers = new()
            {
                new() { QuestionId = question.Id, Value = JsonSerializer.SerializeToElement("answer") }
            }
        });
        var approved = await env.Applications.DecideAsync(
            submitted.ApplicationId,
            new ApplicationDecisionDto { Decision = "approved" },
            "admin");
        Assert.NotNull(approved?.GrantId);

        var manual = await env.AccessGate.CreateGrantAsync(new AccessGrantCreateDto
        {
            TelegramId = 2002,
            Permissions = new List<string> { UserPermissions.DownloadBuilds }
        }, "admin");

        Assert.True(await env.Campaigns.DeleteCampaignAsync(campaign.Id, "admin"));

        Assert.False(await env.Context.ApplicationCampaigns.AsNoTracking()
            .AnyAsync(c => c.Id == campaign.Id));
        Assert.False(await env.Context.RecruitmentApplications.AsNoTracking()
            .AnyAsync(a => a.CampaignId == campaign.Id));
        Assert.False(await env.Context.ApplicationQuestions.AsNoTracking()
            .AnyAsync(q => q.CampaignId == campaign.Id));
        Assert.Equal(0, await env.Context.ApplicationAnswers.AsNoTracking().CountAsync());

        var campaignGrant = await env.Context.AccessGrants.AsNoTracking()
            .SingleAsync(g => g.Id == approved!.GrantId);
        Assert.NotNull(campaignGrant.RevokedAt);
        Assert.Contains(
            UserPermissions.DownloadLauncher,
            UserPermissions.ParseStored(campaignGrant.PermissionsJson, nullMeansAll: true));
        var manualGrant = await env.Context.AccessGrants.AsNoTracking()
            .SingleAsync(g => g.Id == manual.Id);
        Assert.Null(manualGrant.RevokedAt);
        Assert.Contains(
            UserPermissions.DownloadBuilds,
            UserPermissions.ParseStored(manualGrant.PermissionsJson, nullMeansAll: true));

        var audit = await env.Context.AdminAudits.AsNoTracking()
            .SingleAsync(a => a.Action == "delete_application_campaign" &&
                              a.TargetId == campaign.Id);
        Assert.Contains("applications=1", audit.Details ?? string.Empty);
        Assert.Contains("revokedGrants=1", audit.Details ?? string.Empty);
    }

    [Fact]
    public async Task UserPermissions_AreCheckedPerProtectedSurface()
    {
        using var env = new ApplicationTestEnvironment();
        await env.SetAccessGateAsync(enabled: true);
        var user = await env.SeedUserAsync("scoped-player", telegramId: 3003);

        var grant = await env.AccessGate.CreateGrantAsync(new AccessGrantCreateDto
        {
            UserId = user.Id,
            Permissions = new List<string> { UserPermissions.DownloadLauncher }
        }, "admin");
        Assert.Contains(UserPermissions.DownloadLauncher, grant.Permissions);
        Assert.True((await env.AccessGate.CheckAsync(
            user.Id, null, UserPermissions.DownloadLauncher)).Allowed);
        Assert.False((await env.AccessGate.CheckAsync(
            user.Id, null, UserPermissions.DownloadBuilds)).Allowed);
        Assert.False((await env.AccessGate.CheckAsync(
            user.Id, null, UserPermissions.AuthLogin)).Allowed);

        await env.AccessGate.UpdateGrantAsync(grant.Id, new AccessGrantUpdateDto
        {
            Permissions = new List<string> { UserPermissions.AuthLogin, UserPermissions.GameAuth }
        }, "admin");
        Assert.True((await env.AccessGate.CheckAsync(
            user.Id, null, UserPermissions.AuthLogin)).Allowed);
        Assert.True((await env.AccessGate.CheckAsync(
            user.Id, null, UserPermissions.GameAuth)).Allowed);
        Assert.False((await env.AccessGate.CheckAsync(
            user.Id, null, UserPermissions.DownloadLauncher)).Allowed);
    }

    [Fact]
    public async Task DefaultPermissions_AndApprovedRecruitmentPermissions_AreMerged()
    {
        using var env = new ApplicationTestEnvironment();
        await env.SetAccessGateAsync(
            true,
            defaultPermissions: new[] { UserPermissions.AuthLogin, UserPermissions.ServersList });
        var user = await env.SeedUserAsync("approved-player", telegramId: 4004);
        var campaign = await env.Campaigns.CreateCampaignAsync(new ApplicationCampaignWriteDto
        {
            Slug = "permissions-merge",
            Title = "Permissions merge",
            Kind = ApplicationCampaignKinds.Recruitment,
            Status = ApplicationCampaignStatuses.Draft,
            Permissions = new List<string> { UserPermissions.DownloadLauncher }
        }, "admin");
        Assert.Equal(new[] { UserPermissions.DownloadLauncher }, campaign.Permissions);
        var question = await env.Campaigns.CreateQuestionAsync(campaign.Id, new ApplicationQuestionWriteDto
        {
            Title = "Q",
            QuestionType = ApplicationQuestionTypes.Text,
            IsRequired = true
        }, "admin");
        await env.Campaigns.SetStatusAsync(campaign.Id, ApplicationCampaignStatuses.Open, "admin");

        var before = await env.AccessGate.GetEffectivePermissionsAsync(user.Id, user.TelegramId);
        Assert.Contains(UserPermissions.AuthLogin, before);
        Assert.Contains(UserPermissions.ServersList, before);
        Assert.DoesNotContain(UserPermissions.DownloadLauncher, before);

        var submitted = await env.Applications.SubmitAsync(new TelegramApplicationSubmitDto
        {
            TelegramId = user.TelegramId!.Value,
            CampaignId = campaign.Id,
            Answers = new()
            {
                new() { QuestionId = question.Id, Value = JsonSerializer.SerializeToElement("ok") }
            }
        });
        await env.Applications.DecideAsync(
            submitted.ApplicationId,
            new ApplicationDecisionDto { Decision = "approved" },
            "admin");

        var after = await env.AccessGate.GetEffectivePermissionsAsync(user.Id, user.TelegramId);
        Assert.Contains(UserPermissions.DownloadLauncher, after);
        Assert.DoesNotContain(UserPermissions.GameAuth, after);
        Assert.True((await env.AccessGate.CheckAsync(
            user.Id, null, UserPermissions.DownloadLauncher)).Allowed);
    }

    [Fact]
    public async Task BotCommandPolicy_AppliesDefaultAndGrantedUserPermissions()
    {
        using var env = new ApplicationTestEnvironment();
        await env.SetAccessGateAsync(
            true,
            defaultPermissions: new[]
            {
                UserPermissions.BotServers,
                UserPermissions.ServersList,
                UserPermissions.BotHelp
            });
        var policy = new TelegramBotCommandPolicyService(
            env.Context,
            NullLogger<TelegramBotCommandPolicyService>.Instance,
            env.AccessGate);

        var access = await policy.ResolveAccessAsync(6006);
        Assert.DoesNotContain("servers", access.DisabledCommands);
        Assert.Contains("download", access.DisabledCommands);
        Assert.Contains("profile", access.DisabledCommands);
        Assert.DoesNotContain("help", access.DisabledCommands);

        env.Context.AccessGrants.Add(new AccessGrant
        {
            TelegramId = 6006,
            SourceType = AccessGrantSourceTypes.Manual,
            GrantedBy = "admin",
            PermissionsJson = UserPermissions.Serialize(new[]
            {
                UserPermissions.BotProfile,
                UserPermissions.BotDownload,
                UserPermissions.DownloadLauncher
            }),
            CreatedAt = DateTimeOffset.UtcNow
        });
        await env.Context.SaveChangesAsync();

        access = await policy.ResolveAccessAsync(6006);
        Assert.DoesNotContain("download", access.DisabledCommands);
        Assert.DoesNotContain("profile", access.DisabledCommands);
    }

    [Fact]
    public async Task ApplicationAvailability_CountsOnlyOpenCampaignsInsideTheirTimeWindow()
    {
        using var env = new ApplicationTestEnvironment();
        await env.SeedCampaignAsync(
            slug: "active-recruitment",
            status: ApplicationCampaignStatuses.Open,
            kind: ApplicationCampaignKinds.Recruitment);
        await env.SeedCampaignAsync(
            slug: "future-survey",
            status: ApplicationCampaignStatuses.Open,
            kind: ApplicationCampaignKinds.Survey,
            startsAt: DateTimeOffset.UtcNow.AddHours(1));
        await env.SeedCampaignAsync(
            slug: "expired-survey",
            status: ApplicationCampaignStatuses.Open,
            kind: ApplicationCampaignKinds.Survey,
            endsAt: DateTimeOffset.UtcNow.AddMinutes(-1));
        await env.SeedCampaignAsync(
            slug: "paused-survey",
            status: ApplicationCampaignStatuses.Paused,
            kind: ApplicationCampaignKinds.Survey);

        var availability = await env.Applications.GetApplicationAvailabilityAsync();
        Assert.True(availability.HasRecruitment);
        Assert.False(availability.HasSurvey);
        Assert.Equal(1, availability.RecruitmentCount);
        Assert.Equal(0, availability.SurveyCount);

        var open = await env.Applications.GetOpenCampaignsAsync(123);
        var only = Assert.Single(open.Campaigns);
        Assert.Equal("active-recruitment", only.Slug);

        await env.SeedCampaignAsync(
            slug: "active-survey",
            status: ApplicationCampaignStatuses.Open,
            kind: ApplicationCampaignKinds.Survey);
        availability = await env.Applications.GetApplicationAvailabilityAsync();
        Assert.True(availability.HasAny);
        Assert.True(availability.HasSurvey);
        Assert.Equal(1, availability.SurveyCount);
    }

    private static ApplicationAnnouncementService CreateAnnouncements(ApplicationTestEnvironment env) =>
        new(
            env.Context,
            env.Audit,
            NullLogger<ApplicationAnnouncementService>.Instance,
            env.Notifications);

    private static async Task<RecruitmentApplication> SeedApplicationWithAnswersAsync(
        ApplicationTestEnvironment env,
        ApplicationCampaign campaign,
        long telegramId,
        string status,
        DateTimeOffset createdAt,
        Dictionary<long, (string Text, string Json)> answers)
    {
        var application = new RecruitmentApplication
        {
            CampaignId = campaign.Id,
            TelegramId = telegramId,
            Status = status,
            CreatedAt = createdAt
        };
        env.Context.RecruitmentApplications.Add(application);
        await env.Context.SaveChangesAsync();
        var sort = 0;
        foreach (var pair in answers)
        {
            env.Context.ApplicationAnswers.Add(new ApplicationAnswer
            {
                ApplicationId = application.Id,
                QuestionId = pair.Key,
                SortOrder = sort++,
                QuestionTitleSnapshot = "Q",
                AnswerText = pair.Value.Text,
                AnswerJson = pair.Value.Json
            });
        }
        await env.Context.SaveChangesAsync();
        return application;
    }
}
