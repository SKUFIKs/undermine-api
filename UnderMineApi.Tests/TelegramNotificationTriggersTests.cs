using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UnderMineApi.Controllers;
using UnderMineApi.Data;
using UnderMineApi.Domain.Entities;
using UnderMineApi.DTOs;
using UnderMineApi.Models;
using UnderMineApi.Options;
using UnderMineApi.Services;
using UnderMineApi.Services.PasswordHasher;
using UnderMineApi.Services.Registration;
using UnderMineApi.Services.Security;
using UnderMineApi.Services.Telegram;
using Xunit;
using OptionsFactory = Microsoft.Extensions.Options.Options;

namespace UnderMineApi.Tests;

public class TelegramNotificationTriggersTests
{
    [Fact]
    public async Task Login_NotifiesOnlyForNewIpWhenHistoryAlreadyExists()
    {
        using var env = new NotificationTestEnvironment();
        var hasher = new BcryptPasswordHasher();
        var telegram = new TelegramVerificationService(
            env.Context, OptionsFactory.Create(env.Options), env.Users,
            NullLogger<TelegramVerificationService>.Instance, env.Access);
        var auth = new AuthController(
            env.Context,
            NullLogger<AuthController>.Instance,
            env.Jwt,
            env.Access,
            env.Users,
            OptionsFactory.Create(new RegistrationOptions()),
            hasher,
            telegram,
            OptionsFactory.Create(env.Options),
            env.Notifications);

        var user = await env.SeedUserAsync(
            "steve", telegramId: 777, passwordHash: hasher.HashPassword("secret123"));
        env.Context.UserIpHistory.Add(new UserIpHistory
        {
            UserId = user.Id,
            Ip = "198.51.100.1",
            FirstSeen = 100,
            LastSeen = 100,
            SeenCount = 1
        });
        await env.Context.SaveChangesAsync();

        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.42");
        auth.ControllerContext = new ControllerContext { HttpContext = http };

        var result = await auth.Login(new LogRequestDto { Login = "steve", Password = "secret123" });
        Assert.IsType<OkObjectResult>(result);

        var notification = await env.Context.TelegramNotifications.AsNoTracking().SingleAsync();
        Assert.Equal(TelegramNotificationEventTypes.LoginNewIp, notification.EventType);
        Assert.Equal(777, notification.ChatId);
        Assert.Equal(user.Id, notification.UserId);
        Assert.Equal($"auth.login_new_ip:{user.Id}:203.0.113.42", notification.DedupKey);
        using (var payload = JsonDocument.Parse(notification.PayloadJson))
        {
            Assert.Equal("203.0.113.42", payload.RootElement.GetProperty("ip").GetString());
            Assert.Equal("steve", payload.RootElement.GetProperty("username").GetString());
        }
        Assert.DoesNotContain("secret123", notification.PayloadJson);

        // Same IP again must not create another notification.
        var second = await auth.Login(new LogRequestDto { Login = "steve", Password = "secret123" });
        Assert.IsType<OkObjectResult>(second);
        Assert.Equal(1, await env.Context.TelegramNotifications.CountAsync());

        // A user with no login history yet does not trigger on the very first login.
        var fresh = await env.SeedUserAsync(
            "fresh", telegramId: 778, passwordHash: hasher.HashPassword("secret123"));
        http.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.77");
        var freshResult = await auth.Login(new LogRequestDto { Login = "fresh", Password = "secret123" });
        Assert.IsType<OkObjectResult>(freshResult);
        Assert.Equal(1, await env.Context.TelegramNotifications.CountAsync());

        // A user whose only history is the current IP (registration IP) does not trigger either.
        var known = await env.SeedUserAsync(
            "known", telegramId: 779, passwordHash: hasher.HashPassword("secret123"));
        env.Context.UserIpHistory.Add(new UserIpHistory
        {
            UserId = known.Id, Ip = "203.0.113.77", FirstSeen = 1, LastSeen = 1, SeenCount = 1
        });
        await env.Context.SaveChangesAsync();
        var knownResult = await auth.Login(new LogRequestDto { Login = "known", Password = "secret123" });
        Assert.IsType<OkObjectResult>(knownResult);
        Assert.Equal(1, await env.Context.TelegramNotifications.CountAsync());
    }

    [Fact]
    public async Task PasswordChanged_EmitsSelfAndAdminEvents_WithoutSecrets()
    {
        using var env = new NotificationTestEnvironment();
        var user = await env.SeedUserAsync(
            "steve", telegramId: 777,
            passwordHash: new BcryptPasswordHasher().HashPassword("OldPass123"));

        var own = await env.Users.ChangeOwnPasswordAsync(user.Id, "OldPass123", "NewPass123");
        Assert.True(own.Success, own.Error);

        var admin = await env.Users.ChangePasswordAsync(user.Id, "AdminPass123", "admin");
        Assert.True(admin.Success, admin.Error);

        var rows = await env.Context.TelegramNotifications.AsNoTracking()
            .OrderBy(n => n.Id).ToListAsync();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.Equal(TelegramNotificationEventTypes.PasswordChanged, row.EventType));
        Assert.All(rows, row => Assert.DoesNotContain("Pass123", row.PayloadJson));

        using (var firstPayload = JsonDocument.Parse(rows[0].PayloadJson))
            Assert.Equal("self", firstPayload.RootElement.GetProperty("initiatedBy").GetString());
        using (var secondPayload = JsonDocument.Parse(rows[1].PayloadJson))
            Assert.Equal("admin", secondPayload.RootElement.GetProperty("initiatedBy").GetString());
        Assert.Equal($"auth.password_changed:{user.Id}:1", rows[0].DedupKey);
        Assert.Equal($"auth.password_changed:{user.Id}:2", rows[1].DedupKey);

        await env.Notifications.UpdatePrefsAsync(
            777, new TelegramUpdateNotificationPrefsRequestDto { PasswordChanged = false });

        var muted = await env.Users.ChangePasswordAsync(user.Id, "AnotherPass123", "admin");
        Assert.True(muted.Success, muted.Error);
        Assert.Equal(2, await env.Context.TelegramNotifications.CountAsync());
    }

    [Fact]
    public async Task BanAndUnban_EmitEventsWithoutBannedByOrEvidence()
    {
        using var env = new NotificationTestEnvironment();
        var user = await env.SeedUserAsync("steve", telegramId: 777);
        var muted = await env.SeedUserAsync("muted", telegramId: 778);
        env.Context.TelegramNotificationPrefs.Add(new TelegramNotificationPrefs
        {
            UserId = muted.Id, LoginNewIp = true, PasswordChanged = true, BanEvents = false,
            IsBotBlocked = false, UpdatedAt = DateTimeOffset.UtcNow
        });
        await env.Context.SaveChangesAsync();

        var expiresAt = DateTimeOffset.UtcNow.AddDays(7).ToUnixTimeSeconds();
        var evidence = new[]
        {
            new UploadedBanEvidence("screenshot.png", "image/png", 4, "hash", new byte[] { 1, 2, 3, 4 })
        };

        var banned = await env.Users.BanUserAsync(
            user.Id,
            new BanRequestDto { Reason = "Cheating in ranked matches", ExpiresAt = expiresAt },
            evidence,
            "moderator");
        Assert.True(banned.Success, banned.Error);

        var row = await env.Context.TelegramNotifications.AsNoTracking().SingleAsync();
        Assert.Equal(TelegramNotificationEventTypes.AccountBanned, row.EventType);
        Assert.Equal($"account.banned:{user.Id}:{await env.Context.UserBans.MaxAsync(b => b.Id)}", row.DedupKey);
        using (var payload = JsonDocument.Parse(row.PayloadJson))
        {
            Assert.Equal("Cheating in ranked matches", payload.RootElement.GetProperty("reason").GetString());
            Assert.Equal(expiresAt, payload.RootElement.GetProperty("expiresAt").GetInt64());
            Assert.False(payload.RootElement.TryGetProperty("bannedBy", out _));
            Assert.False(payload.RootElement.TryGetProperty("evidence", out _));
        }
        Assert.DoesNotContain("screenshot.png", row.PayloadJson);

        var mutedBan = await env.Users.BanUserAsync(
            muted.Id,
            new BanRequestDto { Reason = "Another violation reason", ExpiresAt = null },
            evidence,
            "moderator");
        Assert.True(mutedBan.Success, mutedBan.Error);
        Assert.Equal(1, await env.Context.TelegramNotifications.CountAsync());

        var unbanned = await env.Users.UnbanUserAsync(user.Id, "moderator");
        Assert.True(unbanned.Success, unbanned.Error);
        var events = await env.Context.TelegramNotifications.AsNoTracking().OrderBy(n => n.Id).ToListAsync();
        Assert.Equal(TelegramNotificationEventTypes.AccountUnbanned, events[1].EventType);
        Assert.StartsWith($"account.unbanned:{user.Id}:", events[1].DedupKey);
    }

    [Fact]
    public async Task ServerAlerts_AntiFlapRecoveryLowTpsAndInactiveReset()
    {
        using var env = new NotificationTestEnvironment(o =>
        {
            o.AdminAlertChatId = -100500;
            o.ServerDownFailureThreshold = 2;
            o.ServerLowTpsThreshold = 15.0;
            o.ServerLowTpsSamples = 2;
            o.ServerLowTpsCooldownMinutes = 15;
        });
        var ping = new TriggerPingService
        {
            Result = new MinecraftPingResult(false, null, null, null, null, null, "refused")
        };
        var metrics = new TriggerMetricsService
        {
            Result = MinecraftMetricsResult.Failed("not configured")
        };
        var server = new ServerManifest
        {
            ServerName = "Main", AppVersion = "1.21.1", LoaderType = "neoforge",
            IpAddress = "127.0.0.1:25565", IsActive = true, MetricsUrl = "http://127.0.0.1:9000/metrics"
        };
        env.Context.ServerManifests.Add(server);
        await env.Context.SaveChangesAsync();

        var state = new ServerAlertState();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ServerPing:Concurrency"] = "4" })
            .Build();
        var service = new ServerStatusService(
            env.Context, ping, metrics, config, NullLogger<ServerStatusService>.Instance,
            OptionsFactory.Create(env.Options), state, env.Notifications);

        await service.PingAllAsync();
        Assert.Empty(await env.Context.TelegramNotifications.AsNoTracking().ToListAsync());

        await service.PingAllAsync();
        var down = await env.Context.TelegramNotifications.AsNoTracking().SingleAsync();
        Assert.Equal(TelegramNotificationEventTypes.ServerDown, down.EventType);
        Assert.Equal(-100500, down.ChatId);
        Assert.Equal($"server.down:{server.Id}:never", down.DedupKey);

        await service.PingAllAsync();
        Assert.Equal(1, await env.Context.TelegramNotifications.CountAsync());

        ping.Result = new MinecraftPingResult(true, 5, 20, "1.21.1", "Test", 42, null);
        metrics.Result = new MinecraftMetricsResult(true, 5, 20, 19.7, 50, 1000, 200, 10, null);
        await service.PingAllAsync();
        var up = await env.Context.TelegramNotifications.AsNoTracking()
            .SingleAsync(n => n.EventType == TelegramNotificationEventTypes.ServerUp);
        using (var payload = JsonDocument.Parse(up.PayloadJson))
        {
            Assert.Equal(42, payload.RootElement.GetProperty("latencyMs").GetInt32());
            Assert.True(payload.RootElement.GetProperty("downtimeSeconds").GetInt64() >= 0);
        }

        metrics.Result = new MinecraftMetricsResult(true, 5, 20, 10.0, 80, 1000, 200, 10, null);
        await service.PingAllAsync();
        Assert.Equal(2, await env.Context.TelegramNotifications.CountAsync());
        await service.PingAllAsync();
        var low = await env.Context.TelegramNotifications.AsNoTracking()
            .SingleAsync(n => n.EventType == TelegramNotificationEventTypes.ServerLowTps);
        using (var payload = JsonDocument.Parse(low.PayloadJson))
        {
            Assert.Equal(10.0, payload.RootElement.GetProperty("tps").GetDouble());
        }

        await service.PingAllAsync();
        Assert.Equal(1, await env.Context.TelegramNotifications
            .CountAsync(n => n.EventType == TelegramNotificationEventTypes.ServerLowTps));

        // Deactivating resets anti-flap state so re-enabling does not produce a false server.up.
        env.Options.AdminAlertChatId = -100500;
        var serverRow = await env.Context.ServerManifests.SingleAsync(s => s.Id == server.Id);
        serverRow.IsActive = false;
        await env.Context.SaveChangesAsync();
        await service.PingAllAsync();

        serverRow.IsActive = true;
        await env.Context.SaveChangesAsync();
        ping.Result = new MinecraftPingResult(true, 5, 20, "1.21.1", "Test", 42, null);
        await service.PingAllAsync();
        Assert.Equal(1, await env.Context.TelegramNotifications
            .CountAsync(n => n.EventType == TelegramNotificationEventTypes.ServerUp));
    }

    [Fact]
    public async Task BuildCompletedAndFinalFailure_ProduceSafeTruncatedPayloads()
    {
        using var env = new NotificationTestEnvironment(o => o.AdminAlertChatId = -100500);
        var build = new BuildInstance
        {
            Id = 42,
            BuildId = "build-guid",
            Name = "Tech Pack",
            McVersion = "1.21.1",
            LoaderType = "neoforge",
            LoaderVersion = "21.1.0"
        };

        Assert.False(BuildWorkerService.ShouldNotifyBuildFailed(1));
        Assert.False(BuildWorkerService.ShouldNotifyBuildFailed(2));
        Assert.True(BuildWorkerService.ShouldNotifyBuildFailed(3));

        Assert.True(await env.Notifications.NotifyBuildCompletedAsync(build, 128, 93.4, 1000));
        Assert.False(await env.Notifications.NotifyBuildCompletedAsync(build, 128, 93.4, 1001));

        var completed = await env.Context.TelegramNotifications.AsNoTracking().SingleAsync();
        Assert.Equal("build.completed:42", completed.DedupKey);
        using (var payload = JsonDocument.Parse(completed.PayloadJson))
        {
            Assert.Equal("Tech Pack", payload.RootElement.GetProperty("name").GetString());
            Assert.Equal(128, payload.RootElement.GetProperty("totalFiles").GetInt32());
            Assert.Equal(93.4, payload.RootElement.GetProperty("durationSeconds").GetDouble());
        }

        var error = new string('e', 600);
        Assert.True(await env.Notifications.NotifyBuildFailedAsync(build, 3, error, 1002));
        var failed = await env.Context.TelegramNotifications.AsNoTracking()
            .SingleAsync(n => n.EventType == TelegramNotificationEventTypes.BuildFailed);
        Assert.Equal("build.failed:42", failed.DedupKey);
        using (var payload = JsonDocument.Parse(failed.PayloadJson))
        {
            Assert.Equal(3, payload.RootElement.GetProperty("attempts").GetInt32());
            Assert.Equal(300, payload.RootElement.GetProperty("error").GetString()!.Length);
        }
    }

    [Fact]
    public async Task ReportCreated_EmitsWithoutLogsOrIp_AndFallbackUsesReportsViewPermission()
    {
        using var env = new NotificationTestEnvironment(o => o.AdminAlertChatId = -100500);
        var user = await env.SeedUserAsync("steve", telegramId: 777);
        var reports = new ClientReportService(
            env.Context, NullLogger<ClientReportService>.Instance, env.Notifications);

        var form = new ClientReportForm
        {
            Kind = "launcher",
            Title = "Launcher crash",
            Summary = "Secret summary that must not be in payload",
            MinecraftVersion = "1.21.1",
            Loader = "neoforge",
            Os = "Windows 11",
            Consent = true,
            ConsentVersion = "1",
            DeviceId = "device-0123456789abcdef",
            LauncherLog = new FormFile(
                new MemoryStream(Encoding.UTF8.GetBytes("secret log content")),
                0, 19, "LauncherLog", "launcher.log")
        };

        var reportId = await reports.CreateAsync(form, user.Id, "203.0.113.50");
        var notification = await env.Context.TelegramNotifications.AsNoTracking().SingleAsync();
        Assert.Equal(TelegramNotificationEventTypes.ReportCreated, notification.EventType);
        Assert.Equal(-100500, notification.ChatId);
        Assert.Null(notification.UserId);
        Assert.Equal($"report.created:{reportId}", notification.DedupKey);

        using (var payload = JsonDocument.Parse(notification.PayloadJson))
        {
            Assert.Equal(reportId, payload.RootElement.GetProperty("reportId").GetInt64());
            Assert.Equal("launcher", payload.RootElement.GetProperty("kind").GetString());
            Assert.Equal("steve", payload.RootElement.GetProperty("username").GetString());
            Assert.Equal("1.21.1", payload.RootElement.GetProperty("minecraftVersion").GetString());
            Assert.True(payload.RootElement.TryGetProperty("os", out _));
        }
        Assert.DoesNotContain("Secret summary", notification.PayloadJson);
        Assert.DoesNotContain("secret log content", notification.PayloadJson);
        Assert.DoesNotContain("203.0.113.50", notification.PayloadJson);

        var report = await env.Context.ClientReports.AsNoTracking().SingleAsync(r => r.Id == reportId);
        Assert.False(await env.Notifications.NotifyReportCreatedAsync(report, "steve", 1000));
        Assert.Equal(1, await env.Context.TelegramNotifications.CountAsync());

        env.Options.AdminAlertChatId = null;
        var mod = await env.SeedUserAsync("mod", telegramId: 1002, role: "moderator");
        var admin = await env.SeedUserAsync("admin", telegramId: 1001, role: "admin");
        var plain = await env.SeedUserAsync("plain", telegramId: 1003, role: "user");
        env.Permissions.Grant("moderator", Permissions.ReportsView);

        env.Context.TelegramNotifications.RemoveRange(env.Context.TelegramNotifications);
        await env.Context.SaveChangesAsync();

        Assert.True(await env.Notifications.NotifyReportCreatedAsync(report, "steve", 1001));
        env.Context.ChangeTracker.Clear();
        var fallback = await env.Context.TelegramNotifications.AsNoTracking().OrderBy(n => n.Id).ToListAsync();
        Assert.Equal(2, fallback.Count);
        Assert.Equal(new[] { admin.Id, mod.Id }.OrderBy(id => id),
            fallback.Select(n => n.UserId!.Value).OrderBy(id => id));
        Assert.All(fallback, n => Assert.Equal($"report.created:{reportId}:{n.ChatId}", n.DedupKey));
        Assert.DoesNotContain(fallback, n => n.UserId == plain.Id);
    }

    private sealed class TriggerPingService : IMinecraftServerPingService
    {
        public MinecraftPingResult Result { get; set; } = new(true, 0, 20, "1.21.1", "Test", 10, null);
        public Task<MinecraftPingResult> PingAsync(string address, CancellationToken ct = default) =>
            Task.FromResult(Result);
    }

    private sealed class TriggerMetricsService : IMinecraftMetricsService
    {
        public MinecraftMetricsResult Result { get; set; } = MinecraftMetricsResult.Failed("not configured");
        public Task<MinecraftMetricsResult> ScrapeAsync(
            string metricsUrl,
            bool skipTlsVerify,
            double? previousTickCount,
            double? previousTickSum,
            long? previousCheckedAt,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result);
    }
}
