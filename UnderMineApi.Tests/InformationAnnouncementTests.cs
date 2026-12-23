using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using UnderMineApi.Controllers;
using UnderMineApi.DTOs;
using UnderMineApi.Extensions;
using UnderMineApi.Models;
using UnderMineApi.Services;
using UnderMineApi.Services.Security;
using Xunit;

namespace UnderMineApi.Tests;

public sealed class InformationAnnouncementTests
{
    [Fact]
    public async Task Crud_NormalizesGroupAndDirectAnnouncements_AndAuditsWithoutText()
    {
        using var env = new ApplicationTestEnvironment();
        var service = CreateService(env);

        var created = await service.CreateAsync(
            new InformationAnnouncementWriteDto
            {
                Title = "  Important update  ",
                Text = "  Maintenance window tonight  ",
                Kind = " GROUP ",
                IsEnabled = true,
                ChatIds = new long[] { 0, -1001, -1001, -1002 },
                TargetRoles = new[] { "ADMIN", "moderator" },
                ExcludeBanned = false
            },
            "admin");

        Assert.True(created.Id > 0);
        Assert.Equal("Important update", created.Title);
        Assert.Equal("Maintenance window tonight", created.Text);
        Assert.Equal(InformationAnnouncementKinds.Group, created.Kind);
        Assert.True(created.IsEnabled);
        Assert.False(created.ExcludeBanned);
        Assert.Equal(new long[] { -1001, -1002 }, created.ChatIds);
        Assert.Empty(created.TargetRoles);
        Assert.Null(created.LastSentAt);
        Assert.Equal(0, created.LastSentCount);
        var createdAt = created.CreatedAt;

        env.Context.ChangeTracker.Clear();
        var stored = await env.Context.InformationAnnouncements
            .AsNoTracking()
            .SingleAsync(a => a.Id == created.Id);
        Assert.Equal("[-1001,-1002]", stored.ChatIdsJson);
        Assert.Null(stored.TargetRolesJson);
        Assert.False(stored.ExcludeBanned);

        var updated = await service.UpdateAsync(
            created.Id,
            new InformationAnnouncementWriteDto
            {
                Title = "  Direct notice  ",
                Text = "  Read the rules  ",
                Kind = "DIRECT",
                IsEnabled = false,
                ChatIds = new long[] { -1001 },
                TargetRoles = new[] { "ADMIN", "user", "Moderator", "admin" },
                ExcludeBanned = true
            },
            "admin");

        Assert.NotNull(updated);
        Assert.Equal("Direct notice", updated!.Title);
        Assert.Equal("Read the rules", updated.Text);
        Assert.Equal(InformationAnnouncementKinds.Direct, updated.Kind);
        Assert.False(updated.IsEnabled);
        Assert.Empty(updated.ChatIds);
        Assert.Equal(new[] { "admin", "user", "moderator" }, updated.TargetRoles);
        Assert.Equal(createdAt, updated.CreatedAt);
        Assert.True(updated.UpdatedAt >= created.UpdatedAt);

        env.Context.ChangeTracker.Clear();
        stored = await env.Context.InformationAnnouncements
            .AsNoTracking()
            .SingleAsync(a => a.Id == created.Id);
        Assert.Null(stored.ChatIdsJson);
        Assert.Equal("[\"admin\",\"user\",\"moderator\"]", stored.TargetRolesJson);

        Assert.Null(await service.UpdateAsync(999999, new InformationAnnouncementWriteDto
        {
            Title = "Missing",
            Text = "Missing",
            Kind = InformationAnnouncementKinds.Group
        }, "admin"));
        Assert.False(await service.DeleteAsync(999999, "admin"));
        Assert.True(await service.DeleteAsync(created.Id, "admin"));
        Assert.False(await service.DeleteAsync(created.Id, "admin"));

        var audits = await env.Context.AdminAudits
            .AsNoTracking()
            .Where(a => a.TargetType == "information_announcement")
            .ToListAsync();
        Assert.Contains(audits, a => a.Action == "create_information_announcement");
        Assert.Contains(audits, a => a.Action == "update_information_announcement");
        Assert.Contains(audits, a => a.Action == "delete_information_announcement");
        Assert.All(audits, a =>
        {
            var details = a.Details ?? string.Empty;
            Assert.DoesNotContain("Important update", details);
            Assert.DoesNotContain("Maintenance window", details);
            Assert.DoesNotContain("Direct notice", details);
            Assert.DoesNotContain("Read the rules", details);
        });
    }

    [Fact]
    public async Task Crud_RejectsInvalidFields()
    {
        using var env = new ApplicationTestEnvironment();
        var service = CreateService(env);

        async Task ExpectInvalidAsync(InformationAnnouncementWriteDto dto)
        {
            var ex = await Assert.ThrowsAsync<ApplicationOperationException>(
                () => service.CreateAsync(dto, "admin"));
            Assert.Equal("INVALID_REQUEST", ex.ErrorCode);
        }

        await ExpectInvalidAsync(new InformationAnnouncementWriteDto
        {
            Title = "   ",
            Text = "Text",
            Kind = InformationAnnouncementKinds.Group
        });
        await ExpectInvalidAsync(new InformationAnnouncementWriteDto
        {
            Title = new string('t', 201),
            Text = "Text",
            Kind = InformationAnnouncementKinds.Group
        });
        await ExpectInvalidAsync(new InformationAnnouncementWriteDto
        {
            Title = "Title",
            Text = "   ",
            Kind = InformationAnnouncementKinds.Group
        });
        await ExpectInvalidAsync(new InformationAnnouncementWriteDto
        {
            Title = "Title",
            Text = new string('x', 3501),
            Kind = InformationAnnouncementKinds.Group
        });
        await ExpectInvalidAsync(new InformationAnnouncementWriteDto
        {
            Title = "Title",
            Text = "Text",
            Kind = "channel"
        });
        await ExpectInvalidAsync(new InformationAnnouncementWriteDto
        {
            Title = "Title",
            Text = "Text",
            Kind = InformationAnnouncementKinds.Group,
            ChatIds = Enumerable.Range(1, 51).Select(i => -(long)i).ToArray()
        });
        await ExpectInvalidAsync(new InformationAnnouncementWriteDto
        {
            Title = "Title",
            Text = "Text",
            Kind = InformationAnnouncementKinds.Direct,
            TargetRoles = new[] { "owner" }
        });
    }

    [Fact]
    public async Task GroupSend_QueuesSelectedChatsWithThreadId_AndUpdatesLastSent()
    {
        using var env = new ApplicationTestEnvironment();
        var service = CreateService(env);
        var chats = CreateChatService(env);

        await chats.SyncChatAsync(new TelegramKnownChatSyncDto
        {
            ChatId = -1001,
            ChatType = "supergroup",
            Title = "News",
            BotStatus = "administrator",
            DefaultThreadId = 42
        });
        await chats.SyncChatAsync(new TelegramKnownChatSyncDto
        {
            ChatId = -1002,
            ChatType = "channel",
            Title = "Updates",
            BotStatus = "member"
        });

        var created = await service.CreateAsync(new InformationAnnouncementWriteDto
        {
            Title = "Server news",
            Text = "Restart at 20:00",
            Kind = InformationAnnouncementKinds.Group,
            IsEnabled = true,
            ChatIds = new long[] { -1001, -1002 }
        }, "admin");

        var response = await service.SendAsync(created.Id, "admin");

        Assert.Equal(2, response.Queued);
        Assert.Equal(0, response.Skipped);
        Assert.Equal(2, response.Total);
        Assert.Equal(InformationAnnouncementKinds.Group, response.Kind);
        Assert.NotNull(response.LastSentAt);
        Assert.False(string.IsNullOrWhiteSpace(response.Message));

        env.Context.ChangeTracker.Clear();
        var notifications = await env.Context.TelegramNotifications
            .AsNoTracking()
            .Where(n => n.EventType == TelegramNotificationEventTypes.AnnouncementGroup)
            .OrderBy(n => n.ChatId)
            .ToListAsync();
        Assert.Equal(2, notifications.Count);
        Assert.Equal(new[] { -1002L, -1001L }, notifications.Select(n => n.ChatId));
        Assert.All(notifications, n => Assert.Null(n.UserId));

        var news = notifications.Single(n => n.ChatId == -1001);
        var updates = notifications.Single(n => n.ChatId == -1002);
        using (var payload = JsonDocument.Parse(news.PayloadJson))
        {
            Assert.Equal(created.Id, payload.RootElement.GetProperty("announcementId").GetInt64());
            Assert.Equal("Server news", payload.RootElement.GetProperty("title").GetString());
            Assert.Equal("Restart at 20:00", payload.RootElement.GetProperty("messageText").GetString());
            Assert.Equal(42, payload.RootElement.GetProperty("threadId").GetInt32());
        }
        using (var payload = JsonDocument.Parse(updates.PayloadJson))
        {
            Assert.Equal(JsonValueKind.Null, payload.RootElement.GetProperty("threadId").ValueKind);
        }

        var newsParts = news.DedupKey!.Split(':');
        Assert.Equal("information_announcement.group", newsParts[0]);
        Assert.Equal(created.Id.ToString(), newsParts[1]);
        Assert.Equal("-1001", newsParts[2]);
        Assert.Equal("0", newsParts[4]);
        var updatesParts = updates.DedupKey!.Split(':');
        Assert.Equal("-1002", updatesParts[2]);
        Assert.Equal("1", updatesParts[4]);

        var stored = await env.Context.InformationAnnouncements
            .AsNoTracking()
            .SingleAsync(a => a.Id == created.Id);
        Assert.Equal(response.LastSentAt, stored.LastSentAt);
        Assert.Equal(2, stored.LastSentCount);

        var audit = await env.Context.AdminAudits
            .AsNoTracking()
            .SingleAsync(a => a.Action == "send_information_announcement");
        Assert.Equal("information_announcement", audit.TargetType);
        Assert.Equal(created.Id, audit.TargetId);
        Assert.DoesNotContain("Server news", audit.Details ?? string.Empty);
        Assert.DoesNotContain("Restart at 20:00", audit.Details ?? string.Empty);
        Assert.Contains("queued=2", audit.Details ?? string.Empty);
    }

    [Fact]
    public async Task GroupSend_RejectsDisabledMissingUnknownAndInactiveChats()
    {
        using var env = new ApplicationTestEnvironment();
        var service = CreateService(env);
        var chats = CreateChatService(env);

        await chats.SyncChatAsync(new TelegramKnownChatSyncDto
        {
            ChatId = -1003,
            ChatType = "channel",
            Title = "Disabled",
            BotStatus = "member",
            IsAnnouncementEnabled = false
        });
        await chats.SyncChatAsync(new TelegramKnownChatSyncDto
        {
            ChatId = -1004,
            ChatType = "supergroup",
            Title = "Bot left",
            BotStatus = "left"
        });

        var disabled = await service.CreateAsync(new InformationAnnouncementWriteDto
        {
            Title = "Disabled",
            Text = "Text",
            Kind = InformationAnnouncementKinds.Group,
            IsEnabled = false,
            ChatIds = new long[] { -1003 }
        }, "admin");
        var disabledEx = await Assert.ThrowsAsync<ApplicationOperationException>(
            () => service.SendAsync(disabled.Id, "admin"));
        Assert.Equal("ANNOUNCEMENT_DISABLED", disabledEx.ErrorCode);

        var noChats = await service.CreateAsync(new InformationAnnouncementWriteDto
        {
            Title = "No chats",
            Text = "Text",
            Kind = InformationAnnouncementKinds.Group,
            ChatIds = Array.Empty<long>()
        }, "admin");
        var noChatsEx = await Assert.ThrowsAsync<ApplicationOperationException>(
            () => service.SendAsync(noChats.Id, "admin"));
        Assert.Equal("ANNOUNCEMENT_CHATS_REQUIRED", noChatsEx.ErrorCode);

        var unknown = await service.CreateAsync(new InformationAnnouncementWriteDto
        {
            Title = "Unknown",
            Text = "Text",
            Kind = InformationAnnouncementKinds.Group,
            ChatIds = new long[] { -999 }
        }, "admin");
        var unknownEx = await Assert.ThrowsAsync<ApplicationOperationException>(
            () => service.SendAsync(unknown.Id, "admin"));
        Assert.Equal("ANNOUNCEMENT_CHAT_NOT_FOUND", unknownEx.ErrorCode);

        var inactive = await service.CreateAsync(new InformationAnnouncementWriteDto
        {
            Title = "Inactive",
            Text = "Text",
            Kind = InformationAnnouncementKinds.Group,
            ChatIds = new long[] { -1003 }
        }, "admin");
        var inactiveEx = await Assert.ThrowsAsync<ApplicationOperationException>(
            () => service.SendAsync(inactive.Id, "admin"));
        Assert.Equal("ANNOUNCEMENT_CHAT_UNAVAILABLE", inactiveEx.ErrorCode);

        var botLeft = await service.CreateAsync(new InformationAnnouncementWriteDto
        {
            Title = "Bot left",
            Text = "Text",
            Kind = InformationAnnouncementKinds.Group,
            ChatIds = new long[] { -1004 }
        }, "admin");
        var botLeftEx = await Assert.ThrowsAsync<ApplicationOperationException>(
            () => service.SendAsync(botLeft.Id, "admin"));
        Assert.Equal("ANNOUNCEMENT_CHAT_UNAVAILABLE", botLeftEx.ErrorCode);
    }

    [Fact]
    public async Task DirectSend_FiltersRolesAndActiveBans_SkipsBlockedBotUsers_AndQueuesPayload()
    {
        using var env = new ApplicationTestEnvironment();
        var service = CreateService(env);

        var admin = await env.SeedUserAsync("admin_user", role: "admin", telegramId: 1001);
        var modBanned = await env.SeedUserAsync("mod_banned", role: "moderator", telegramId: 1002);
        var modBlocked = await env.SeedUserAsync("mod_blocked", role: "moderator", telegramId: 1003);
        var modOk = await env.SeedUserAsync("mod_ok", role: "moderator", telegramId: 1004);
        await env.SeedUserAsync("regular_user", role: "user", telegramId: 1005);
        await env.SeedUserAsync("unlinked_admin", role: "admin", telegramId: null);

        await env.BanUserAsync(modBanned);

        var modExpiredBan = await env.SeedUserAsync("mod_expired_ban", role: "moderator", telegramId: 1006);
        env.Context.UserBans.Add(new UserBans
        {
            UserId = modExpiredBan.Id,
            IsActive = true,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds(),
            Reason = "expired",
            BannedBy = "admin",
            CreatedAt = DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeSeconds()
        });
        env.Context.TelegramNotificationPrefs.Add(new TelegramNotificationPrefs
        {
            UserId = modBlocked.Id,
            IsBotBlocked = true,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        await env.Context.SaveChangesAsync();

        var created = await service.CreateAsync(new InformationAnnouncementWriteDto
        {
            Title = "Direct notice",
            Text = "Read the rules",
            Kind = InformationAnnouncementKinds.Direct,
            IsEnabled = true,
            ChatIds = new long[] { -1001 },
            TargetRoles = new[] { "ADMIN", "Moderator" },
            ExcludeBanned = true
        }, "admin");
        Assert.Empty(created.ChatIds);
        Assert.Equal(new[] { "admin", "moderator" }, created.TargetRoles);

        var response = await service.SendAsync(created.Id, "admin");

        // Audience after role selection: admin, modBanned, modBlocked, modOk, modExpiredBan.
        Assert.Equal(5, response.Total);
        Assert.Equal(3, response.Queued);
        Assert.Equal(2, response.Skipped);
        Assert.Equal(InformationAnnouncementKinds.Direct, response.Kind);
        Assert.NotNull(response.LastSentAt);
        Assert.False(string.IsNullOrWhiteSpace(response.Message));

        env.Context.ChangeTracker.Clear();
        var notifications = await env.Context.TelegramNotifications
            .AsNoTracking()
            .Where(n => n.EventType == TelegramNotificationEventTypes.AnnouncementDirect)
            .OrderBy(n => n.ChatId)
            .ToListAsync();
        Assert.Equal(3, notifications.Count);
        Assert.Equal(
            new[] { 1001L, 1004L, 1006L },
            notifications.Select(n => n.ChatId).ToArray());
        Assert.Equal(
            new long?[] { admin.Id, modOk.Id, modExpiredBan.Id },
            notifications.Select(n => n.UserId).ToArray());
        Assert.DoesNotContain(notifications, n => n.ChatId == 1002 || n.ChatId == 1003);
        Assert.DoesNotContain(notifications, n => n.ChatId == 1005);

        foreach (var notification in notifications)
        {
            using var payload = JsonDocument.Parse(notification.PayloadJson);
            Assert.Equal(created.Id, payload.RootElement.GetProperty("announcementId").GetInt64());
            Assert.Equal("Direct notice", payload.RootElement.GetProperty("title").GetString());
            Assert.Equal("Read the rules", payload.RootElement.GetProperty("messageText").GetString());
            Assert.StartsWith(
                $"information_announcement.direct:{created.Id}:{notification.ChatId}:",
                notification.DedupKey);
        }

        var firstParts = notifications[0].DedupKey!.Split(':');
        Assert.Equal("information_announcement.direct", firstParts[0]);
        Assert.Equal(created.Id.ToString(), firstParts[1]);
        Assert.Equal("1001", firstParts[2]);
        Assert.Equal("0", firstParts[4]);

        var stored = await env.Context.InformationAnnouncements
            .AsNoTracking()
            .SingleAsync(a => a.Id == created.Id);
        Assert.Equal(response.LastSentAt, stored.LastSentAt);
        Assert.Equal(3, stored.LastSentCount);
    }

    [Fact]
    public async Task DirectSend_ExcludeBannedFalse_IncludesBanned_AndEmptyAudienceUsesMessage()
    {
        using var env = new ApplicationTestEnvironment();
        var service = CreateService(env);

        var banned = await env.SeedUserAsync("banned_user", role: "user", telegramId: 2001);
        await env.SeedUserAsync("regular_user", role: "user", telegramId: 2002);
        var blocked = await env.SeedUserAsync("blocked_user", role: "user", telegramId: 2003);
        await env.SeedUserAsync("moderator_user", role: "moderator", telegramId: 2004);
        await env.BanUserAsync(banned);
        env.Context.TelegramNotificationPrefs.Add(new TelegramNotificationPrefs
        {
            UserId = blocked.Id,
            IsBotBlocked = true,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        await env.Context.SaveChangesAsync();

        var allRoles = await service.CreateAsync(new InformationAnnouncementWriteDto
        {
            Title = "All users",
            Text = "General notice",
            Kind = InformationAnnouncementKinds.Direct,
            TargetRoles = Array.Empty<string>(),
            ExcludeBanned = false
        }, "admin");
        var response = await service.SendAsync(allRoles.Id, "admin");
        Assert.Equal(4, response.Total);
        Assert.Equal(3, response.Queued);
        Assert.Equal(1, response.Skipped);

        env.Context.ChangeTracker.Clear();
        var queuedChatIds = await env.Context.TelegramNotifications
            .AsNoTracking()
            .Where(n => n.EventType == TelegramNotificationEventTypes.AnnouncementDirect)
            .Select(n => n.ChatId)
            .ToListAsync();
        Assert.Contains(2001, queuedChatIds);
        Assert.Contains(2002, queuedChatIds);
        Assert.DoesNotContain(2003, queuedChatIds);
        Assert.Contains(2004, queuedChatIds);

        var moderatorOnly = await service.CreateAsync(new InformationAnnouncementWriteDto
        {
            Title = "Moderators",
            Text = "Moderator notice",
            Kind = InformationAnnouncementKinds.Direct,
            TargetRoles = new[] { "MODERATOR" },
            ExcludeBanned = false
        }, "admin");
        var moderatorResponse = await service.SendAsync(moderatorOnly.Id, "admin");
        Assert.Equal(1, moderatorResponse.Total);
        Assert.Equal(1, moderatorResponse.Queued);
        Assert.Equal(0, moderatorResponse.Skipped);

        var emptyAudience = await service.CreateAsync(new InformationAnnouncementWriteDto
        {
            Title = "Nobody",
            Text = "No admins linked",
            Kind = InformationAnnouncementKinds.Direct,
            TargetRoles = new[] { "admin" },
            ExcludeBanned = true
        }, "admin");
        var emptyResponse = await service.SendAsync(emptyAudience.Id, "admin");
        Assert.Equal(0, emptyResponse.Total);
        Assert.Equal(0, emptyResponse.Queued);
        Assert.Equal(0, emptyResponse.Skipped);
        Assert.False(string.IsNullOrWhiteSpace(emptyResponse.Message));
        Assert.NotNull(emptyResponse.LastSentAt);

        env.Context.ChangeTracker.Clear();
        var stored = await env.Context.InformationAnnouncements
            .AsNoTracking()
            .SingleAsync(a => a.Id == emptyAudience.Id);
        Assert.Equal(0, stored.LastSentCount);
        Assert.NotNull(stored.LastSentAt);
    }

    [Fact]
    public async Task Send_WhenTelegramNotificationsDisabled_Throws503()
    {
        using var env = new ApplicationTestEnvironment(notificationsEnabled: false);
        var service = CreateService(env);
        var chats = CreateChatService(env);

        await chats.SyncChatAsync(new TelegramKnownChatSyncDto
        {
            ChatId = -1001,
            ChatType = "channel",
            Title = "News",
            BotStatus = "member"
        });
        await env.SeedUserAsync("user_one", role: "user", telegramId: 3001);

        var group = await service.CreateAsync(new InformationAnnouncementWriteDto
        {
            Title = "Group",
            Text = "Text",
            Kind = InformationAnnouncementKinds.Group,
            ChatIds = new long[] { -1001 }
        }, "admin");
        var groupEx = await Assert.ThrowsAsync<ApplicationOperationException>(
            () => service.SendAsync(group.Id, "admin"));
        Assert.Equal(503, groupEx.StatusCode);
        Assert.Equal("TELEGRAM_DISABLED", groupEx.ErrorCode);

        var direct = await service.CreateAsync(new InformationAnnouncementWriteDto
        {
            Title = "Direct",
            Text = "Text",
            Kind = InformationAnnouncementKinds.Direct
        }, "admin");
        var directEx = await Assert.ThrowsAsync<ApplicationOperationException>(
            () => service.SendAsync(direct.Id, "admin"));
        Assert.Equal(503, directEx.StatusCode);
        Assert.Equal("TELEGRAM_DISABLED", directEx.ErrorCode);
    }

    [Fact]
    public void PermissionsAndControllerAttributes_ExposeAnnouncementContract()
    {
        Assert.Equal("announcements.view", Permissions.AnnouncementsView);
        Assert.Equal("announcements.manage", Permissions.AnnouncementsManage);
        Assert.Contains(Permissions.All, p => p.Key == Permissions.AnnouncementsView);
        Assert.Contains(Permissions.All, p => p.Key == Permissions.AnnouncementsManage);
        Assert.Contains(Permissions.AllKeys, key => key == Permissions.AnnouncementsView);
        Assert.Contains(Permissions.AllKeys, key => key == Permissions.AnnouncementsManage);

        Assert.Equal("announcement.group", TelegramNotificationEventTypes.AnnouncementGroup);
        Assert.Equal("announcement.direct", TelegramNotificationEventTypes.AnnouncementDirect);
        Assert.Contains(TelegramNotificationEventTypes.AnnouncementGroup, TelegramNotificationEventTypes.All);
        Assert.Contains(TelegramNotificationEventTypes.AnnouncementDirect, TelegramNotificationEventTypes.All);

        var controller = typeof(AdminAnnouncementsController);
        Assert.NotNull(controller.GetCustomAttribute<AuthorizeAttribute>());
        Assert.Equal(
            "api/v{version:apiVersion}/admin/announcements",
            controller.GetCustomAttribute<RouteAttribute>()?.Template);
        Assert.Equal(
            RateLimitingExtensions.AdminPolicy,
            controller.GetCustomAttribute<EnableRateLimitingAttribute>()?.PolicyName);

        AssertPolicy(nameof(AdminAnnouncementsController.List), Permissions.AnnouncementsView);
        AssertPolicy(nameof(AdminAnnouncementsController.ListChats), Permissions.AnnouncementsView);
        AssertPolicy(nameof(AdminAnnouncementsController.UpsertChat), Permissions.AnnouncementsManage);
        AssertPolicy(nameof(AdminAnnouncementsController.DeleteChat), Permissions.AnnouncementsManage);
        AssertPolicy(nameof(AdminAnnouncementsController.Create), Permissions.AnnouncementsManage);
        AssertPolicy(nameof(AdminAnnouncementsController.Update), Permissions.AnnouncementsManage);
        AssertPolicy(nameof(AdminAnnouncementsController.Delete), Permissions.AnnouncementsManage);
        AssertPolicy(nameof(AdminAnnouncementsController.Send), Permissions.AnnouncementsManage);
    }

    private static void AssertPolicy(string methodName, string expectedPolicy)
    {
        var method = typeof(AdminAnnouncementsController).GetMethod(methodName);
        Assert.NotNull(method);
        var authorize = method!.GetCustomAttribute<AuthorizeAttribute>();
        Assert.NotNull(authorize);
        Assert.Equal(expectedPolicy, authorize!.Policy);
    }

    private static InformationAnnouncementService CreateService(ApplicationTestEnvironment env) =>
        new(
            env.Context,
            env.Audit,
            NullLogger<InformationAnnouncementService>.Instance,
            env.Notifications);

    private static ApplicationAnnouncementService CreateChatService(ApplicationTestEnvironment env) =>
        new(
            env.Context,
            env.Audit,
            NullLogger<ApplicationAnnouncementService>.Instance,
            env.Notifications);
}
