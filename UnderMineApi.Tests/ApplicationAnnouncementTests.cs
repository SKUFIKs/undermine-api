using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using UnderMineApi.DTOs;
using UnderMineApi.Models;
using UnderMineApi.Services;
using Xunit;

namespace UnderMineApi.Tests;

public sealed class ApplicationAnnouncementTests
{
    [Fact]
    public async Task SyncChat_PreservesManualTopicAndSwitch_AndListsChats()
    {
        using var env = new ApplicationTestEnvironment();
        var service = CreateAnnouncements(env);

        var created = await service.SyncChatAsync(new TelegramKnownChatSyncDto
        {
            ChatId = -100500,
            ChatType = "supergroup",
            Title = "UnderMine News",
            Username = "@under_news",
            BotStatus = "administrator",
            DefaultThreadId = 42
        });
        Assert.Equal(-100500, created.ChatId);
        Assert.Equal("supergroup", created.ChatType);
        Assert.Equal("administrator", created.BotStatus);
        Assert.Equal(42, created.DefaultThreadId);
        Assert.True(created.IsAnnouncementEnabled);

        // A later membership update without explicit thread/enabled values keeps admin settings.
        var updated = await service.SyncChatAsync(new TelegramKnownChatSyncDto
        {
            ChatId = -100500,
            ChatType = "supergroup",
            Title = "UnderMine News",
            BotStatus = "member"
        });
        Assert.Equal("member", updated.BotStatus);
        Assert.Equal(42, updated.DefaultThreadId);
        Assert.True(updated.IsAnnouncementEnabled);

        var chats = await service.ListChatsAsync();
        var chat = Assert.Single(chats);
        Assert.Equal("UnderMine News", chat.Title);
    }

    [Fact]
    public async Task ManualChats_UpsertAndRemove_AreAudited()
    {
        using var env = new ApplicationTestEnvironment();
        var service = CreateAnnouncements(env);

        var saved = await service.UpsertChatAsync(new AnnouncementChatWriteDto
        {
            ChatId = -100600,
            DefaultThreadId = 7,
            Title = "Новости",
            IsAnnouncementEnabled = true
        }, "admin");
        Assert.Equal(-100600, saved.ChatId);
        Assert.Equal(7, saved.DefaultThreadId);
        Assert.Equal("supergroup", saved.ChatType);

        Assert.True(await service.RemoveChatAsync(-100600, "admin"));
        Assert.False(await service.RemoveChatAsync(-100600, "admin"));
        Assert.Empty(await env.Context.TelegramKnownChats.AsNoTracking().ToListAsync());

        var actions = await env.Context.AdminAudits.AsNoTracking()
            .Where(a => a.TargetType == "telegram_known_chat")
            .Select(a => a.Action)
            .ToListAsync();
        Assert.Contains("update_announcement_chat", actions);
        Assert.Contains("delete_announcement_chat", actions);
    }

    [Fact]
    public async Task AnnounceCampaign_QueuesOutboxWithThreadAndAudits_AndRejectsDisabledChat()
    {
        using var env = new ApplicationTestEnvironment();
        var service = CreateAnnouncements(env);
        var campaign = await env.SeedCampaignAsync(slug: "beta", status: ApplicationCampaignStatuses.Open);
        await service.SyncChatAsync(new TelegramKnownChatSyncDto
        {
            ChatId = -100500,
            ChatType = "supergroup",
            Title = "News",
            BotStatus = "administrator",
            DefaultThreadId = 42
        });

        var result = await service.AnnounceCampaignAsync(
            campaign.Id,
            new ApplicationCampaignAnnounceRequestDto
            {
                ChatIds = new List<long> { -100500 },
                MessageText = "Открыт набор «Beta»!"
            },
            "admin");

        Assert.Equal(1, result.Queued);
        Assert.Equal(new[] { -100500L }, result.ChatIds);

        var notification = await env.Context.TelegramNotifications.AsNoTracking()
            .SingleAsync(n => n.EventType == TelegramNotificationEventTypes.ApplicationCampaignAnnounced);
        Assert.Equal(-100500, notification.ChatId);
        Assert.Null(notification.UserId);
        Assert.StartsWith($"application.campaign_announced:{campaign.Id}:-100500:manual:", notification.DedupKey);
        using (var payload = JsonDocument.Parse(notification.PayloadJson))
        {
            Assert.Equal(campaign.Id, payload.RootElement.GetProperty("campaignId").GetInt64());
            Assert.Equal("beta", payload.RootElement.GetProperty("campaignSlug").GetString());
            Assert.Equal("Beta access", payload.RootElement.GetProperty("campaignTitle").GetString());
            Assert.Equal("Открыт набор «Beta»!", payload.RootElement.GetProperty("messageText").GetString());
            Assert.Equal(42, payload.RootElement.GetProperty("threadId").GetInt32());
        }

        var audit = await env.Context.AdminAudits.AsNoTracking()
            .SingleAsync(a => a.Action == "announce_application_campaign");
        Assert.Equal("application_campaign", audit.TargetType);
        Assert.Equal(campaign.Id, audit.TargetId);
        Assert.DoesNotContain("Открыт набор", audit.Details ?? string.Empty);

        await service.SyncChatAsync(new TelegramKnownChatSyncDto
        {
            ChatId = -100700,
            ChatType = "channel",
            Title = "Disabled",
            BotStatus = "member",
            IsAnnouncementEnabled = false
        });
        var exception = await Assert.ThrowsAsync<ApplicationOperationException>(() =>
            service.AnnounceCampaignAsync(
                campaign.Id,
                new ApplicationCampaignAnnounceRequestDto
                {
                    ChatIds = new List<long> { -100700 },
                    MessageText = "Text"
                },
                "admin"));
        Assert.Equal("ANNOUNCEMENT_CHAT_UNAVAILABLE", exception.ErrorCode);
    }

    [Fact]
    public async Task OpeningCampaign_AnnouncesConfiguredChatsOnce_AndPersistsSettings()
    {
        using var env = new ApplicationTestEnvironment();
        var announcements = CreateAnnouncements(env);
        var campaigns = new ApplicationCampaignService(
            env.Context,
            env.Audit,
            NullLogger<ApplicationCampaignService>.Instance,
            announcements);
        await announcements.SyncChatAsync(new TelegramKnownChatSyncDto
        {
            ChatId = -100500,
            ChatType = "channel",
            Title = "Announcements",
            BotStatus = "administrator"
        });

        var created = await campaigns.CreateCampaignAsync(new ApplicationCampaignWriteDto
        {
            Slug = "alpha",
            Title = "Alpha",
            Status = ApplicationCampaignStatuses.Draft,
            AnnounceOnOpen = true,
            AnnouncementChatIds = new List<long> { -100500 },
            AnnouncementText = "Стартуем!"
        }, "admin");
        Assert.True(created.AnnounceOnOpen);
        Assert.Equal(new[] { -100500L }, created.AnnouncementChatIds);
        Assert.Equal("Стартуем!", created.AnnouncementText);

        await campaigns.CreateQuestionAsync(created.Id, new ApplicationQuestionWriteDto
        {
            Title = "Ник",
            QuestionType = ApplicationQuestionTypes.Text,
            IsRequired = true,
            IsActive = true,
            Config = new ApplicationQuestionConfigDto { MinLength = 2, MaxLength = 32 }
        }, "admin");

        var opened = await campaigns.SetStatusAsync(created.Id, ApplicationCampaignStatuses.Open, "admin");
        Assert.NotNull(opened);
        var notification = await env.Context.TelegramNotifications.AsNoTracking()
            .SingleAsync(n => n.EventType == TelegramNotificationEventTypes.ApplicationCampaignAnnounced);
        Assert.Equal(-100500, notification.ChatId);
        Assert.Equal(
            $"application.campaign_announced:{created.Id}:-100500:open",
            notification.DedupKey);
        using (var payload = JsonDocument.Parse(notification.PayloadJson))
        {
            Assert.Equal("Стартуем!", payload.RootElement.GetProperty("messageText").GetString());
            Assert.Equal(JsonValueKind.Null, payload.RootElement.GetProperty("threadId").ValueKind);
        }

        // Staying open must not enqueue another on-open announcement.
        await campaigns.SetStatusAsync(created.Id, ApplicationCampaignStatuses.Open, "admin");
        Assert.Equal(1, await env.Context.TelegramNotifications.CountAsync());

        var audit = await env.Context.AdminAudits.AsNoTracking()
            .SingleAsync(a => a.Action == "announce_application_campaign_on_open");
        Assert.Equal(created.Id, audit.TargetId);
        Assert.Contains("queued=1", audit.Details ?? string.Empty);
    }

    private static ApplicationAnnouncementService CreateAnnouncements(ApplicationTestEnvironment env) =>
        new(
            env.Context,
            env.Audit,
            NullLogger<ApplicationAnnouncementService>.Instance,
            env.Notifications);
}
