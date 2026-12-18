using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UnderMineApi.Controllers;
using UnderMineApi.Data;
using UnderMineApi.Domain.Entities;
using UnderMineApi.DTOs;
using UnderMineApi.Middleware;
using UnderMineApi.Models;
using UnderMineApi.Options;
using UnderMineApi.Services;
using UnderMineApi.Services.Interfaces;
using UnderMineApi.Services.PasswordHasher;
using UnderMineApi.Services.Registration;
using UnderMineApi.Services.Security;
using UnderMineApi.Services.Telegram;
using Xunit;
using OptionsFactory = Microsoft.Extensions.Options.Options;

namespace UnderMineApi.Tests;

public class TelegramNotificationsTests
{
    [Fact]
    public async Task Lease_SelectsDueAndExpiredRows_ThenAckSentAndRetryAreIdempotent()
    {
        using var env = new NotificationTestEnvironment();
        var now = DateTimeOffset.UtcNow;

        var expiredLease = NewNotification(
            "server.down", null, -1001, "server.down:1", now.AddMinutes(-10),
            TelegramNotificationStatuses.Leased, now.AddSeconds(-1), leasedUntil: now.AddMinutes(-1));
        var pendingDue = NewNotification(
            "server.down", null, -1001, "server.down:2", now.AddMinutes(-5),
            TelegramNotificationStatuses.Pending, now.AddSeconds(-1));
        var pendingFuture = NewNotification(
            "server.down", null, -1001, "server.down:3", now.AddMinutes(-4),
            TelegramNotificationStatuses.Pending, now.AddMinutes(10));
        var activeLease = NewNotification(
            "server.down", null, -1001, "server.down:4", now.AddMinutes(-3),
            TelegramNotificationStatuses.Leased, now.AddMinutes(-2), leasedUntil: now.AddMinutes(2));

        env.Context.TelegramNotifications.AddRange(expiredLease, pendingDue, pendingFuture, activeLease);
        await env.Context.SaveChangesAsync();

        var items = await env.Notifications.LeaseAsync(limit: 2, leaseSeconds: 60);

        Assert.Equal(new[] { expiredLease.Id, pendingDue.Id }, items.Select(i => i.Id));
        Assert.True(items[0].Payload.ValueKind == JsonValueKind.Object);
        var rows = await env.Context.TelegramNotifications.AsNoTracking()
            .Where(n => n.Id == expiredLease.Id || n.Id == pendingDue.Id).ToListAsync();
        Assert.All(rows, n =>
        {
            Assert.Equal(TelegramNotificationStatuses.Leased, n.Status);
            Assert.True(n.LeasedUntil > now);
        });

        var first = items[0];
        var second = items[1];
        var processed = await env.Notifications.AckAsync(new[]
        {
            new TelegramNotificationAckResultDto { Id = first.Id, Outcome = "sent" },
            new TelegramNotificationAckResultDto
            {
                Id = second.Id, Outcome = "retry", RetryAfterSeconds = 45, Error = "telegram_429"
            }
        });

        Assert.Equal(2, processed);
        env.Context.ChangeTracker.Clear();

        var sent = await env.Context.TelegramNotifications.AsNoTracking().SingleAsync(n => n.Id == first.Id);
        Assert.Equal(TelegramNotificationStatuses.Sent, sent.Status);
        Assert.NotNull(sent.ProcessedAt);
        Assert.Equal(1, sent.Attempts);
        Assert.Null(sent.LeasedUntil);
        Assert.Null(sent.LastError);

        var retried = await env.Context.TelegramNotifications.AsNoTracking().SingleAsync(n => n.Id == second.Id);
        Assert.Equal(TelegramNotificationStatuses.Pending, retried.Status);
        Assert.Equal(1, retried.Attempts);
        Assert.Equal("telegram_429", retried.LastError);
        Assert.Null(retried.LeasedUntil);
        Assert.True(retried.NextAttemptAt >= now.AddSeconds(44));

        var duplicate = await env.Notifications.AckAsync(new[]
        {
            new TelegramNotificationAckResultDto { Id = first.Id, Outcome = "failed" }
        });
        Assert.Equal(0, duplicate);
    }

    [Fact]
    public async Task Ack_BackoffSchedule_AndMaxAttemptsMovesToFailed()
    {
        using var env = new NotificationTestEnvironment();
        var now = DateTimeOffset.UtcNow;
        var rows = new List<TelegramNotification>();
        for (var attempts = 0; attempts < 5; attempts++)
        {
            rows.Add(NewNotification(
                "auth.password_changed", null, 777, "password:" + attempts, now.AddMinutes(-attempts - 1),
                TelegramNotificationStatuses.Leased, now.AddMinutes(-1), attempts: attempts));
        }

        env.Context.TelegramNotifications.AddRange(rows);
        await env.Context.SaveChangesAsync();

        var expectedBackoff = new[] { 15, 60, 300, 900 };
        for (var i = 0; i < 4; i++)
        {
            var before = DateTimeOffset.UtcNow;
            var result = await env.Notifications.AckAsync(new[]
            {
                new TelegramNotificationAckResultDto { Id = rows[i].Id, Outcome = "retry", Error = "network" }
            });
            var after = DateTimeOffset.UtcNow;
            Assert.Equal(1, result);

            env.Context.ChangeTracker.Clear();
            var row = await env.Context.TelegramNotifications.AsNoTracking().SingleAsync(n => n.Id == rows[i].Id);
            Assert.Equal(TelegramNotificationStatuses.Pending, row.Status);
            Assert.Equal(i + 1, row.Attempts);
            Assert.InRange(row.NextAttemptAt, before.AddSeconds(expectedBackoff[i] - 1), after.AddSeconds(expectedBackoff[i] + 1));
        }

        var fifth = await env.Notifications.AckAsync(new[]
        {
            new TelegramNotificationAckResultDto { Id = rows[4].Id, Outcome = "retry", Error = "network" }
        });
        Assert.Equal(1, fifth);
        env.Context.ChangeTracker.Clear();
        var failed = await env.Context.TelegramNotifications.AsNoTracking().SingleAsync(n => n.Id == rows[4].Id);
        Assert.Equal(TelegramNotificationStatuses.Failed, failed.Status);
        Assert.Equal(5, failed.Attempts);
        Assert.NotNull(failed.ProcessedAt);
        Assert.Equal("network", failed.LastError);
    }

    [Fact]
    public async Task Ack_RetryAfterWinsOverBackoff_AndFailedIsImmediate()
    {
        using var env = new NotificationTestEnvironment();
        var now = DateTimeOffset.UtcNow;
        var retryRow = NewNotification(
            "auth.login_new_ip", null, 777, "retry-after", now.AddMinutes(-2),
            TelegramNotificationStatuses.Leased, now.AddMinutes(-1));
        var failedRow = NewNotification(
            "auth.login_new_ip", null, 777, "failed-now", now.AddMinutes(-3),
            TelegramNotificationStatuses.Leased, now.AddMinutes(-1));
        env.Context.TelegramNotifications.AddRange(retryRow, failedRow);
        await env.Context.SaveChangesAsync();

        var before = DateTimeOffset.UtcNow;
        var processed = await env.Notifications.AckAsync(new[]
        {
            new TelegramNotificationAckResultDto
            {
                Id = retryRow.Id, Outcome = "retry", RetryAfterSeconds = 120, Error = "telegram_429"
            },
            new TelegramNotificationAckResultDto
            {
                Id = failedRow.Id, Outcome = "failed", Error = new string('x', 600)
            }
        });

        Assert.Equal(2, processed);
        env.Context.ChangeTracker.Clear();
        var retried = await env.Context.TelegramNotifications.AsNoTracking().SingleAsync(n => n.Id == retryRow.Id);
        Assert.InRange(retried.NextAttemptAt, before.AddSeconds(119), DateTimeOffset.UtcNow.AddSeconds(121));

        var failed = await env.Context.TelegramNotifications.AsNoTracking().SingleAsync(n => n.Id == failedRow.Id);
        Assert.Equal(TelegramNotificationStatuses.Failed, failed.Status);
        Assert.NotNull(failed.ProcessedAt);
        Assert.Equal(500, failed.LastError!.Length);
    }

    [Fact]
    public async Task Ack_BlockedPersonalMarksPendingForSameUser_AndSetsBotBlockedPref()
    {
        using var env = new NotificationTestEnvironment();
        var user = await env.SeedUserAsync("steve", telegramId: 777);
        var other = await env.SeedUserAsync("alex", telegramId: 888);
        var now = DateTimeOffset.UtcNow;

        var leased = NewNotification(
            "auth.password_changed", user.Id, 777, "blocked-1", now.AddMinutes(-3),
            TelegramNotificationStatuses.Leased, now.AddMinutes(-2));
        var pendingSame = NewNotification(
            "auth.login_new_ip", user.Id, 777, "blocked-2", now.AddMinutes(-2),
            TelegramNotificationStatuses.Pending, now.AddMinutes(-1));
        var pendingOther = NewNotification(
            "auth.login_new_ip", other.Id, 888, "blocked-3", now.AddMinutes(-2),
            TelegramNotificationStatuses.Pending, now.AddMinutes(-1));
        env.Context.TelegramNotifications.AddRange(leased, pendingSame, pendingOther);
        await env.Context.SaveChangesAsync();

        var processed = await env.Notifications.AckAsync(new[]
        {
            new TelegramNotificationAckResultDto
            {
                Id = leased.Id, Outcome = "blocked", Error = "bot_blocked_by_user"
            }
        });
        Assert.Equal(1, processed);
        env.Context.ChangeTracker.Clear();

        Assert.Equal(TelegramNotificationStatuses.Blocked,
            (await env.Context.TelegramNotifications.AsNoTracking().SingleAsync(n => n.Id == leased.Id)).Status);
        Assert.Equal(TelegramNotificationStatuses.Blocked,
            (await env.Context.TelegramNotifications.AsNoTracking().SingleAsync(n => n.Id == pendingSame.Id)).Status);
        Assert.Equal(TelegramNotificationStatuses.Pending,
            (await env.Context.TelegramNotifications.AsNoTracking().SingleAsync(n => n.Id == pendingOther.Id)).Status);

        var prefs = await env.Context.TelegramNotificationPrefs.AsNoTracking().SingleAsync(p => p.UserId == user.Id);
        Assert.True(prefs.IsBotBlocked);
    }

    [Fact]
    public async Task Ack_BlockedGroupMarksGroupPending_WithoutTouchingPrefs()
    {
        using var env = new NotificationTestEnvironment();
        var now = DateTimeOffset.UtcNow;
        var groupLeased = NewNotification(
            "server.down", null, -100500, "group-1", now.AddMinutes(-3),
            TelegramNotificationStatuses.Leased, now.AddMinutes(-2));
        var groupPending = NewNotification(
            "server.up", null, -100500, "group-2", now.AddMinutes(-2),
            TelegramNotificationStatuses.Pending, now.AddMinutes(-1));
        env.Context.TelegramNotifications.AddRange(groupLeased, groupPending);
        await env.Context.SaveChangesAsync();

        var processed = await env.Notifications.AckAsync(new[]
        {
            new TelegramNotificationAckResultDto
            {
                Id = groupLeased.Id, Outcome = "blocked", Error = "bot_blocked_by_user"
            }
        });

        Assert.Equal(1, processed);
        env.Context.ChangeTracker.Clear();
        Assert.Equal(TelegramNotificationStatuses.Blocked,
            (await env.Context.TelegramNotifications.AsNoTracking().SingleAsync(n => n.Id == groupLeased.Id)).Status);
        Assert.Equal(TelegramNotificationStatuses.Blocked,
            (await env.Context.TelegramNotifications.AsNoTracking().SingleAsync(n => n.Id == groupPending.Id)).Status);
        Assert.Empty(await env.Context.TelegramNotificationPrefs.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task Prefs_LazyDefaultsPatchPartialUpdate_AndGetResetsBlocked()
    {
        using var env = new NotificationTestEnvironment();
        var user = await env.SeedUserAsync("steve", telegramId: 777);

        var defaults = await env.Notifications.GetPrefsAsync(777);
        Assert.NotNull(defaults);
        Assert.True(defaults!.LoginNewIp);
        Assert.True(defaults.PasswordChanged);
        Assert.True(defaults.BanEvents);
        Assert.False(defaults.IsBotBlocked);
        Assert.Empty(await env.Context.TelegramNotificationPrefs.AsNoTracking().ToListAsync());

        var updated = await env.Notifications.UpdatePrefsAsync(
            777, new TelegramUpdateNotificationPrefsRequestDto { LoginNewIp = false });
        Assert.NotNull(updated);
        Assert.False(updated!.LoginNewIp);
        Assert.True(updated.PasswordChanged);
        Assert.True(updated.BanEvents);

        var second = await env.Notifications.UpdatePrefsAsync(
            777, new TelegramUpdateNotificationPrefsRequestDto { PasswordChanged = false });
        Assert.False(second!.LoginNewIp);
        Assert.False(second.PasswordChanged);
        Assert.True(second.BanEvents);

        var stored = await env.Context.TelegramNotificationPrefs.SingleAsync(p => p.UserId == user.Id);
        stored.IsBotBlocked = true;
        stored.UpdatedAt = DateTimeOffset.UtcNow;
        await env.Context.SaveChangesAsync();

        var afterGet = await env.Notifications.GetPrefsAsync(777);
        Assert.False(afterGet!.IsBotBlocked);
        env.Context.ChangeTracker.Clear();
        Assert.False((await env.Context.TelegramNotificationPrefs.AsNoTracking().SingleAsync(p => p.UserId == user.Id)).IsBotBlocked);

        var row = await env.Context.TelegramNotificationPrefs.SingleAsync(p => p.UserId == user.Id);
        row.IsBotBlocked = true;
        await env.Context.SaveChangesAsync();

        var telegram = new TelegramVerificationService(
            env.Context, OptionsFactory.Create(env.Options), env.Users,
            NullLogger<TelegramVerificationService>.Instance, env.Access);
        var profile = await telegram.GetUserByTelegramIdAsync(777);
        Assert.NotNull(profile);
        env.Context.ChangeTracker.Clear();
        Assert.False((await env.Context.TelegramNotificationPrefs.AsNoTracking().SingleAsync(p => p.UserId == user.Id)).IsBotBlocked);

        Assert.Null(await env.Notifications.GetPrefsAsync(999999));
        Assert.Null(await env.Notifications.UpdatePrefsAsync(
            999999, new TelegramUpdateNotificationPrefsRequestDto { BanEvents = false }));
    }

    [Fact]
    public async Task Unlink_MarksPendingNotificationsFailed_AndConfirmLinkResetsBlocked()
    {
        using var env = new NotificationTestEnvironment();
        var user = await env.SeedUserAsync("steve", telegramId: null);
        env.Access.Snapshots[user.Id] = new UserAccessSnapshot(true, "user", 0, BanStatus.NotBanned);

        var telegram = new TelegramVerificationService(
            env.Context, OptionsFactory.Create(env.Options), env.Users,
            NullLogger<TelegramVerificationService>.Instance, env.Access);

        env.Context.TelegramNotificationPrefs.Add(new TelegramNotificationPrefs
        {
            UserId = user.Id, LoginNewIp = true, PasswordChanged = true, BanEvents = true,
            IsBotBlocked = true, UpdatedAt = DateTimeOffset.UtcNow
        });
        await env.Context.SaveChangesAsync();

        var started = await telegram.StartLinkAsync(user.Id, "203.0.113.42");
        Assert.True(started.Success, started.Error);
        var linkToken = ExtractStartPayload(started.Challenge!.BotLink);
        var issued = await telegram.IssueCodeAsync(linkToken, 777, "steve_tg");
        Assert.True(issued.Success, issued.Error);
        var confirmed = await telegram.ConfirmAsync(started.Challenge.ChallengeId, issued.Code!, "203.0.113.42");
        Assert.True(confirmed.Success, confirmed.Error);
        env.Context.ChangeTracker.Clear();
        Assert.False((await env.Context.TelegramNotificationPrefs.AsNoTracking().SingleAsync(p => p.UserId == user.Id)).IsBotBlocked);

        var now = DateTimeOffset.UtcNow;
        var pending = NewNotification(
            "auth.login_new_ip", user.Id, 777, "unlink-pending", now, TelegramNotificationStatuses.Pending, now);
        var sent = NewNotification(
            "auth.login_new_ip", user.Id, 777, "unlink-sent", now, TelegramNotificationStatuses.Sent, now, processedAt: now);
        env.Context.TelegramNotifications.AddRange(pending, sent);
        await env.Context.SaveChangesAsync();

        var unlinked = await telegram.UnlinkAsync(777);
        Assert.True(unlinked.Success, unlinked.Error);
        env.Context.ChangeTracker.Clear();

        var pendingRow = await env.Context.TelegramNotifications.AsNoTracking().SingleAsync(n => n.Id == pending.Id);
        Assert.Equal(TelegramNotificationStatuses.Failed, pendingRow.Status);
        Assert.Equal("unlinked", pendingRow.LastError);
        Assert.NotNull(pendingRow.ProcessedAt);

        var sentRow = await env.Context.TelegramNotifications.AsNoTracking().SingleAsync(n => n.Id == sent.Id);
        Assert.Equal(TelegramNotificationStatuses.Sent, sentRow.Status);
    }

    [Fact]
    public async Task Enqueue_DeduplicatesPendingKeys_AndSavepointIsolationKeepsCallerTransactionUsable()
    {
        using var env = new NotificationTestEnvironment();
        var user = await env.SeedUserAsync("steve", telegramId: 777, passwordHash: "x");

        var first = await env.Notifications.NotifyPasswordChangedAsync(user, "self", 1, 1_700_000_000);
        var duplicate = await env.Notifications.NotifyPasswordChangedAsync(user, "self", 1, 1_700_000_001);
        Assert.True(first);
        Assert.False(duplicate);

        var rows = await env.Context.TelegramNotifications.AsNoTracking().ToListAsync();
        var row = Assert.Single(rows);
        Assert.Equal("auth.password_changed:1:1", row.DedupKey);

        var sentAt = DateTimeOffset.UtcNow;
        await env.Context.TelegramNotifications
            .Where(n => n.Id == row.Id)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(n => n.Status, TelegramNotificationStatuses.Sent)
                .SetProperty(n => n.ProcessedAt, sentAt));
        env.Context.ChangeTracker.Clear();

        var again = await env.Notifications.NotifyPasswordChangedAsync(user, "self", 1, 1_700_000_002);
        Assert.True(again);
        Assert.Equal(2, await env.Context.TelegramNotifications.CountAsync());

        // Create another pending row, then invoke a duplicate insert inside a caller transaction.
        var pending = NewNotification(
            "auth.password_changed", user.Id, 777, "savepoint-key", sentAt,
            TelegramNotificationStatuses.Pending, sentAt);
        env.Context.TelegramNotifications.Add(pending);
        await env.Context.SaveChangesAsync();

        await using (var transaction = await env.Context.Database.BeginTransactionAsync())
        {
            var tracked = await env.Context.McAuthAccounts.SingleAsync(u => u.Id == user.Id);
            tracked.RealName = "Changed";
            await env.Context.SaveChangesAsync();

            var duplicateInTransaction = await env.Notifications.NotifyPasswordChangedAsync(
                tracked, "self", 1, 1_700_000_003);
            Assert.False(duplicateInTransaction);

            await transaction.CommitAsync();
        }

        env.Context.ChangeTracker.Clear();
        var reloaded = await env.Context.McAuthAccounts.AsNoTracking().SingleAsync(u => u.Id == user.Id);
        Assert.Equal("Changed", reloaded.RealName);
        Assert.Equal(3, await env.Context.TelegramNotifications.CountAsync());

        var longKey = TelegramNotificationService.NormalizeDedupKey(
            "report.created:" + new string('a', 300));
        Assert.Equal(128, longKey.Length);
    }

    [Fact]
    public async Task Enqueue_SuppressesDisabledBlockedNoTelegramAndDisabledPreference()
    {
        using var env = new NotificationTestEnvironment();
        var noTelegram = await env.SeedUserAsync("no_tg", telegramId: null);
        var blocked = await env.SeedUserAsync("blocked", telegramId: 778);
        var muted = await env.SeedUserAsync("muted", telegramId: 779);
        var linked = await env.SeedUserAsync("linked", telegramId: 780);

        env.Context.TelegramNotificationPrefs.AddRange(
            new TelegramNotificationPrefs
            {
                UserId = blocked.Id, LoginNewIp = true, PasswordChanged = true, BanEvents = true,
                IsBotBlocked = true, UpdatedAt = DateTimeOffset.UtcNow
            },
            new TelegramNotificationPrefs
            {
                UserId = muted.Id, LoginNewIp = false, PasswordChanged = true, BanEvents = true,
                IsBotBlocked = false, UpdatedAt = DateTimeOffset.UtcNow
            });
        await env.Context.SaveChangesAsync();

        Assert.False(await env.Notifications.NotifyLoginNewIpAsync(noTelegram, "203.0.113.1", 1));
        Assert.False(await env.Notifications.NotifyLoginNewIpAsync(blocked, "203.0.113.1", 1));
        Assert.False(await env.Notifications.NotifyLoginNewIpAsync(muted, "203.0.113.1", 1));
        Assert.True(await env.Notifications.NotifyLoginNewIpAsync(linked, "203.0.113.1", 1));

        env.Options.NotificationsEnabled = false;
        Assert.False(await env.Notifications.NotifyPasswordChangedAsync(linked, "self", 2, 2));
    }

    [Fact]
    public async Task AdminRouting_UsesAdminAlertChat_OrFallbackPermissionsWithChatSuffix()
    {
        using var env = new NotificationTestEnvironment();
        var admin = await env.SeedUserAsync("admin", telegramId: 1001, role: "admin");
        var moderator = await env.SeedUserAsync("mod", telegramId: 1002, role: "moderator");
        var banned = await env.SeedUserAsync("banned", telegramId: 1003, role: "moderator");
        var blocked = await env.SeedUserAsync("blocked", telegramId: 1004, role: "moderator");
        var plain = await env.SeedUserAsync("plain", telegramId: 1005, role: "user");
        env.Permissions.Grant("moderator", Permissions.ServersView);

        env.Context.UserBans.Add(new UserBans
        {
            UserId = banned.Id, Reason = "cheating", BannedBy = "root",
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), IsActive = true
        });
        env.Context.TelegramNotificationPrefs.Add(new TelegramNotificationPrefs
        {
            UserId = blocked.Id, LoginNewIp = true, PasswordChanged = true, BanEvents = true,
            IsBotBlocked = true, UpdatedAt = DateTimeOffset.UtcNow
        });
        await env.Context.SaveChangesAsync();

        var server = new ServerManifest
        {
            ServerName = "Main", AppVersion = "1.21.1", LoaderType = "neoforge",
            IpAddress = "127.0.0.1:25565", IsActive = true
        };

        env.Options.AdminAlertChatId = -100500;
        Assert.True(await env.Notifications.NotifyServerDownAsync(server, 100, 200));
        env.Context.ChangeTracker.Clear();
        var direct = await env.Context.TelegramNotifications.AsNoTracking().SingleAsync();
        Assert.Equal(-100500, direct.ChatId);
        Assert.Null(direct.UserId);
        Assert.Equal("server.down:0:100", direct.DedupKey);

        env.Context.TelegramNotifications.RemoveRange(env.Context.TelegramNotifications);
        await env.Context.SaveChangesAsync();
        env.Options.AdminAlertChatId = null;

        Assert.True(await env.Notifications.NotifyServerDownAsync(server, 100, 201));
        env.Context.ChangeTracker.Clear();
        var fallback = await env.Context.TelegramNotifications.AsNoTracking()
            .OrderBy(n => n.Id).ToListAsync();

        Assert.Equal(2, fallback.Count);
        Assert.Equal(new[] { admin.Id, moderator.Id }, fallback.Select(n => n.UserId!.Value).OrderBy(id => id));
        Assert.All(fallback, n => Assert.Equal($"server.down:{server.Id}:100:{n.ChatId}", n.DedupKey));
        Assert.DoesNotContain(fallback, n => n.UserId == banned.Id || n.UserId == blocked.Id || n.UserId == plain.Id);
    }

    [Fact]
    public async Task Controller_ValidatesDisabledInvalidAndMissingUsers()
    {
        using var env = new NotificationTestEnvironment();
        var user = await env.SeedUserAsync("steve", telegramId: 777);
        var controller = new InternalTelegramNotificationsController(env.Notifications);

        var lease = await controller.Lease(new TelegramNotificationLeaseRequestDto { Limit = 5, LeaseSeconds = 30 }, CancellationToken.None);
        Assert.IsType<OkObjectResult>(lease);

        var badAck = await controller.Ack(new TelegramAckNotificationsRequestDto
        {
            Results = new List<TelegramNotificationAckResultDto>
            {
                new() { Id = 1, Outcome = "nonsense" }
            }
        }, CancellationToken.None);
        var badResult = Assert.IsType<ObjectResult>(badAck);
        Assert.Equal(400, badResult.StatusCode);

        var missing = await controller.GetPrefs(888, CancellationToken.None);
        var missingResult = Assert.IsType<ObjectResult>(missing);
        Assert.Equal(404, missingResult.StatusCode);

        env.Options.NotificationsEnabled = false;
        var disabled = await controller.GetPrefs(777, CancellationToken.None);
        var disabledResult = Assert.IsType<ObjectResult>(disabled);
        Assert.Equal(503, disabledResult.StatusCode);
        var payload = JsonSerializer.SerializeToElement(
            disabledResult.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal("TELEGRAM_BOT_DISABLED", payload.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Cleanup_RemovesOnlyExpiredFinalNotifications()
    {
        using var env = new NotificationTestEnvironment();
        var now = DateTimeOffset.UtcNow;
        var old = now.AddDays(-10);
        var fresh = now.AddHours(-1);

        var oldSent = NewNotification("server.down", null, -1, "c1", old, TelegramNotificationStatuses.Sent, old, processedAt: old);
        var oldFailed = NewNotification("server.down", null, -1, "c2", old, TelegramNotificationStatuses.Failed, old, processedAt: old);
        var oldBlocked = NewNotification("server.down", null, -1, "c3", old, TelegramNotificationStatuses.Blocked, old, processedAt: old);
        var oldPending = NewNotification("server.down", null, -1, "c4", old, TelegramNotificationStatuses.Pending, old);
        var oldLeased = NewNotification("server.down", null, -1, "c5", old, TelegramNotificationStatuses.Leased, old, leasedUntil: now.AddMinutes(5));
        var recentSent = NewNotification("server.down", null, -1, "c6", fresh, TelegramNotificationStatuses.Sent, fresh, processedAt: fresh);
        env.Context.TelegramNotifications.AddRange(oldSent, oldFailed, oldBlocked, oldPending, oldLeased, recentSent);
        await env.Context.SaveChangesAsync();

        var result = await TelegramVerificationCleanupService.CleanupAsync(
            env.Context,
            verificationRequired: false,
            unverifiedAccountRetentionHours: 24,
            nowUtc: now.UtcDateTime,
            supportRetentionDays: 0,
            cancellationToken: CancellationToken.None,
            notificationRetentionDays: 7);

        Assert.Equal(3, result.Notifications);
        env.Context.ChangeTracker.Clear();
        var ids = await env.Context.TelegramNotifications.AsNoTracking().Select(n => n.Id).ToListAsync();
        Assert.Equal(new[] { oldPending.Id, oldLeased.Id, recentSent.Id }.OrderBy(x => x), ids.OrderBy(x => x));

        var disabled = await TelegramVerificationCleanupService.CleanupAsync(
            env.Context,
            verificationRequired: false,
            unverifiedAccountRetentionHours: 24,
            nowUtc: now.UtcDateTime,
            supportRetentionDays: 0,
            cancellationToken: CancellationToken.None,
            notificationRetentionDays: 0);
        Assert.Equal(0, disabled.Notifications);
    }

    [Fact]
    public async Task ApiLockMiddleware_AllowsOnlyLeaseAndAckPaths()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(options => options.UseSqlite(connection));
        await using var provider = services.BuildServiceProvider();
        var cache = new ConfigCacheService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ConfigCacheService>.Instance);
        await cache.RefreshCacheAsync();
        cache.IsApiLocked = true;

        var nextCalled = 0;
        var middleware = new ApiLockMiddleware(
            _ => { nextCalled++; return Task.CompletedTask; },
            NullLogger<ApiLockMiddleware>.Instance);

        async Task<(int Next, int Status)> Invoke(string path)
        {
            nextCalled = 0;
            var context = new DefaultHttpContext();
            context.Request.Path = path;
            context.Request.Method = "POST";
            context.Response.Body = new MemoryStream();
            await middleware.InvokeAsync(context, cache);
            return (nextCalled, nextCalled > 0 ? 200 : context.Response.StatusCode);
        }

        var lease = await Invoke("/api/internal/v1/telegram/notifications/lease");
        Assert.Equal((1, 200), lease);
        var ack = await Invoke("/api/internal/v1/telegram/notifications/ack");
        Assert.Equal((1, 200), ack);

        var prefs = await Invoke("/api/internal/v1/telegram/users/777/notifications");
        Assert.Equal((0, 503), prefs);
        var other = await Invoke("/api/internal/v1/telegram/servers");
        Assert.Equal((0, 503), other);
    }

    [Fact]
    public void StartupOptions_DefaultsIncludeNotificationSettings()
    {
        var defaults = new TelegramBotOptions();
        Assert.True(defaults.NotificationsEnabled);
        Assert.Equal(2, defaults.ServerDownFailureThreshold);
        Assert.Equal(15.0, defaults.ServerLowTpsThreshold);
        Assert.Equal(2, defaults.ServerLowTpsSamples);
        Assert.Equal(15, defaults.ServerLowTpsCooldownMinutes);
        Assert.Equal(5, defaults.NotificationMaxAttempts);
        Assert.Equal(60, defaults.NotificationLeaseSeconds);
        Assert.Equal(7, defaults.NotificationRetentionDays);
        Assert.Null(defaults.AdminAlertChatId);
    }

    private static TelegramNotification NewNotification(
        string eventType,
        long? userId,
        long chatId,
        string dedupKey,
        DateTimeOffset createdAt,
        string status,
        DateTimeOffset nextAttemptAt,
        int attempts = 0,
        DateTimeOffset? leasedUntil = null,
        DateTimeOffset? processedAt = null) =>
        new()
        {
            EventType = eventType,
            UserId = userId,
            ChatId = chatId,
            DedupKey = dedupKey,
            PayloadJson = "{\"test\":true}",
            CreatedAt = createdAt,
            NextAttemptAt = nextAttemptAt,
            Status = status,
            Attempts = attempts,
            LeasedUntil = leasedUntil,
            ProcessedAt = processedAt
        };

    private static string ExtractStartPayload(string botLink)
    {
        var query = new Uri(botLink).Query.TrimStart('?');
        var start = query
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .First(part => part.StartsWith("start=", StringComparison.Ordinal));
        return Uri.UnescapeDataString(start["start=".Length..]);
    }
}

internal sealed class NotificationTestEnvironment : IDisposable
{
    public SqliteConnection Connection { get; }
    public AppDbContext Context { get; }
    public TelegramBotOptions Options { get; }
    public FakePermissionService Permissions { get; } = new();
    public FakeAccessService Access { get; } = new();
    public FakeJwtService Jwt { get; } = new();
    public TelegramNotificationService Notifications { get; }
    public UserService Users { get; }
    public PasswordHasherHasher PasswordHasher { get; } = new();

    public NotificationTestEnvironment(Action<TelegramBotOptions>? configure = null)
    {
        Connection = new SqliteConnection("DataSource=:memory:");
        Connection.Open();
        Context = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(Connection).Options);
        Context.Database.EnsureCreated();

        Options = new TelegramBotOptions
        {
            Enabled = true,
            NotificationsEnabled = true,
            VerificationRequired = false,
            Username = "UnderMineBot",
            InternalToken = "01234567890123456789012345678901"
        };
        configure?.Invoke(Options);

        Notifications = new TelegramNotificationService(
            Context,
            OptionsFactory.Create(Options),
            Permissions,
            NullLogger<TelegramNotificationService>.Instance);

        Users = new UserService(
            Context,
            PasswordHasher,
            NullLogger<UserService>.Instance,
            new AdminAuditService(
                Context,
                NullLogger<AdminAuditService>.Instance,
                new HttpContextAccessor()),
            Access,
            Jwt,
            Notifications);
    }

    public async Task<UserAccount> SeedUserAsync(
        string username,
        long? telegramId = null,
        string role = "user",
        string? passwordHash = null)
    {
        var user = new UserAccount
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Username = username,
            RealName = username.ToUpperInvariant(),
            HashPassword = passwordHash ?? "x",
            RegDate = DateTimeOffset.UtcNow.AddDays(-30).ToUnixTimeSeconds(),
            Role = role,
            TelegramId = telegramId,
            TelegramUsername = telegramId.HasValue ? "tg_" + username : null,
            TelegramLinkedAt = telegramId.HasValue ? DateTimeOffset.UtcNow.AddDays(-2).ToUnixTimeSeconds() : null,
            IsTelegramVerified = telegramId.HasValue,
            Stats = new UserData { PlayTime = 60, Murders = 1, Deaths = 2 }
        };
        Context.McAuthAccounts.Add(user);
        await Context.SaveChangesAsync();
        Access.Snapshots[user.Id] = new UserAccessSnapshot(true, role, 0, BanStatus.NotBanned);
        return user;
    }

    public void Dispose()
    {
        Context.Dispose();
        Connection.Dispose();
    }
}

// Small wrapper around the real hasher keeps the fixture constructor expression simple.
internal sealed class PasswordHasherHasher : IPasswordHasher
{
    private readonly BcryptPasswordHasher _inner = new();
    public string HashPassword(string password) => _inner.HashPassword(password);
    public bool VerifyPassword(string password, string hashedPassword) => _inner.VerifyPassword(password, hashedPassword);
}

internal sealed class FakePermissionService : IPermissionService
{
    private readonly Dictionary<string, HashSet<string>> _permissions = new(StringComparer.OrdinalIgnoreCase);

    public void Grant(string role, string permission)
    {
        if (!_permissions.TryGetValue(role, out var set))
        {
            set = new HashSet<string>(StringComparer.Ordinal);
            _permissions[role] = set;
        }
        set.Add(permission);
    }

    public Task<IReadOnlySet<string>> GetPermissionsAsync(string role, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlySet<string>>(_permissions.TryGetValue(role, out var set)
            ? set
            : new HashSet<string>(StringComparer.Ordinal));

    public Task<bool> HasPermissionAsync(string role, string permission, CancellationToken cancellationToken = default) =>
        Task.FromResult(string.Equals(role, Roles.Admin, StringComparison.OrdinalIgnoreCase) ||
                        (_permissions.TryGetValue(role, out var set) && set.Contains(permission)));

    public Task<bool> HasAnyPermissionAsync(
        string role, IEnumerable<string> permissions, CancellationToken cancellationToken = default) =>
        Task.FromResult(string.Equals(role, Roles.Admin, StringComparison.OrdinalIgnoreCase) ||
                        (_permissions.TryGetValue(role, out var set) &&
                         permissions.Any(set.Contains)));

    public Task<(bool Success, string? Error)> SetRolePermissionsAsync(
        string role, IEnumerable<string> permissions, CancellationToken cancellationToken = default) =>
        Task.FromResult<(bool, string?)>((true, null));

    public void Invalidate()
    {
    }
}

internal sealed class FakeAccessService : IUserAccessService
{
    public Dictionary<long, UserAccessSnapshot> Snapshots { get; } = new();

    public Task<UserAccessSnapshot> GetSnapshotAsync(long userId, CancellationToken ct = default) =>
        Task.FromResult(Snapshots.TryGetValue(userId, out var snapshot)
            ? snapshot
            : new UserAccessSnapshot(true, "user", 0, BanStatus.NotBanned));

    public void Invalidate(long userId)
    {
    }
}

internal sealed class FakeJwtService : IJwtService
{
    public string GenerateToken(UserAccount user) => "jwt-" + user.Id;
    public ClaimsPrincipal ValidateToken(string token) => new(new ClaimsIdentity());
}
