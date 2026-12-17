using System.Net;
using System.Text;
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
using UnderMineApi.DTOs;
using UnderMineApi.Metrics;
using UnderMineApi.Models;
using UnderMineApi.Options;
using UnderMineApi.Services;
using UnderMineApi.Services.PasswordHasher;
using UnderMineApi.Services.Telegram;
using Xunit;
using OptionsFactory = Microsoft.Extensions.Options.Options;

namespace UnderMineApi.Tests;

public class Stage4ObservabilityTests
{
    [Fact]
    public async Task ApiMetrics_ExposeStage1To3MetricsWithBoundedLabels()
    {
        AppMetrics.TelegramVerification("raw-action-secret", "raw-result-secret");
        AppMetrics.TelegramVerification("start", "success");
        AppMetrics.TelegramNotificationEnqueued(TelegramNotificationEventTypes.LoginNewIp);
        AppMetrics.TelegramNotificationEnqueued("raw.event.secret");
        AppMetrics.SetSupportTicketsOpen(0);
        AppMetrics.SetTelegramNotificationsPending(0);
        AppMetrics.SetTelegramNotificationsFailed(0);

        var body = await ExportDefaultRegistryAsync();
        foreach (var name in new[]
        {
            "undermine_telegram_verification_total",
            "undermine_telegram_notifications_enqueued_total",
            "undermine_telegram_notifications_pending",
            "undermine_telegram_notifications_failed",
            "undermine_telegram_support_tickets_open"
        })
        {
            Assert.Contains(name, body);
        }

        Assert.Contains("action=\"start\",result=\"success\"", body);
        Assert.Contains("action=\"unknown\",result=\"unknown\"", body);
        Assert.Contains("event_type=\"auth.login_new_ip\"", body);
        Assert.Contains("event_type=\"unknown\"", body);
        Assert.DoesNotContain("raw-action-secret", body);
        Assert.DoesNotContain("raw-result-secret", body);
        Assert.DoesNotContain("raw.event.secret", body);
    }

    [Fact]
    public async Task MetricsSnapshotService_UpdatesTelegramNotificationAndSupportGauges()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["S3:Endpoint"] = "127.0.0.1:1",
                ["S3:UseSsl"] = "false",
                ["S3:Bucket"] = "test-bucket",
                ["S3:AccessKey"] = "key",
                ["S3:SecretKey"] = "secret",
                ["S3:CdnBaseUrl"] = "https://cdn.test"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(options => options.UseSqlite(connection));
        var provider = services.BuildServiceProvider();
        using var _ = provider;
        using var scope = provider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await context.Database.EnsureCreatedAsync();

        var now = DateTimeOffset.UtcNow;
        context.SupportTickets.AddRange(
            new SupportTicket
            {
                TelegramId = 101, Status = SupportTicketStatuses.Open,
                ConsecutiveUserMessages = 1, CreatedAt = now, UpdatedAt = now
            },
            new SupportTicket
            {
                TelegramId = 102, Status = SupportTicketStatuses.Open,
                ConsecutiveUserMessages = 1, CreatedAt = now, UpdatedAt = now
            },
            new SupportTicket
            {
                TelegramId = 103, Status = SupportTicketStatuses.Answered,
                ConsecutiveUserMessages = 1, CreatedAt = now, UpdatedAt = now
            });
        TelegramNotification Notification(string status, string key) => new()
        {
            EventType = TelegramNotificationEventTypes.LoginNewIp,
            ChatId = 101,
            PayloadJson = "{}",
            Status = status,
            DedupKey = key,
            CreatedAt = now,
            NextAttemptAt = now
        };
        context.TelegramNotifications.AddRange(
            Notification(TelegramNotificationStatuses.Pending, "pending-1"),
            Notification(TelegramNotificationStatuses.Pending, "pending-2"),
            Notification(TelegramNotificationStatuses.Failed, "failed-1"),
            Notification(TelegramNotificationStatuses.Failed, "failed-2"),
            Notification(TelegramNotificationStatuses.Failed, "failed-3"),
            Notification(TelegramNotificationStatuses.Sent, "sent-1"));
        await context.SaveChangesAsync();

        var s3 = new S3StorageService(
            config, new StubHttpClientFactory(), NullLogger<S3StorageService>.Instance);
        var snapshotServices = new ServiceCollection();
        snapshotServices.AddLogging();
        snapshotServices.AddDbContext<AppDbContext>(options => options.UseSqlite(connection));
        snapshotServices.AddSingleton<IConfiguration>(config);
        snapshotServices.AddSingleton(s3);
        var snapshotProvider = snapshotServices.BuildServiceProvider();
        using var __ = snapshotProvider;

        var snapshot = new MetricsSnapshotService(
            snapshotProvider.GetRequiredService<IServiceScopeFactory>(),
            config,
            NullLogger<MetricsSnapshotService>.Instance);
        await snapshot.CollectAsync(CancellationToken.None);

        var body = await ExportDefaultRegistryAsync();
        AssertGauge(body, "undermine_telegram_support_tickets_open", 2);
        AssertGauge(body, "undermine_telegram_notifications_pending", 2);
        AssertGauge(body, "undermine_telegram_notifications_failed", 3);
        AssertGauge(body, "undermine_storage_up", 1);
    }

    [Fact]
    public async Task LoggingPrivacy_ServicesAndAdminControllerDoNotLogSensitiveContent()
    {
        using var env = new AdminTestEnvironment();
        var target = await env.SeedUserAsync("target", telegramId: 4501, role: "user");
        await env.SeedUserAsync("admin", telegramId: 4502, role: "admin");

        // ClientReportService: admin note/title/summary are never logged.
        const string reportSecretTitle = "REPORT_TITLE_SECRET_450";
        const string reportSecretSummary = "REPORT_SUMMARY_SECRET_450";
        const string reportSecretNote = "REPORT_NOTE_SECRET_450";
        const string reportSecretReply = "REPORT_REPLY_SECRET_450";
        var report = new ClientReport
        {
            UserId = target.Id,
            DeviceId = "device-0123456789abcdef",
            Kind = "launcher",
            Title = reportSecretTitle,
            Summary = reportSecretSummary,
            Status = "new",
            ConsentVersion = "1",
            CreatedAt = 100
        };
        env.Context.ClientReports.Add(report);
        await env.Context.SaveChangesAsync();
        var reportLogger = new CapturingLogger<ClientReportService>();
        var reports = new ClientReportService(
            env.Context, reportLogger, env.Notifications, env.Audit);
        var updated = await reports.UpdateAsync(
            report.Id, "resolved", reportSecretNote, reportSecretReply, "admin", viaTelegram: true);
        Assert.NotNull(updated);
        var reportLogs = string.Join("\n", reportLogger.Entries);
        Assert.DoesNotContain(reportSecretTitle, reportLogs);
        Assert.DoesNotContain(reportSecretSummary, reportLogs);
        Assert.DoesNotContain(reportSecretNote, reportLogs);
        Assert.DoesNotContain(reportSecretReply, reportLogs);

        // UserService ban: reason and evidence bytes are never logged.
        const string banSecretReason = "BAN_REASON_SECRET_450";
        const string evidenceBytes = "EVIDENCE_BYTES_SECRET_450";
        var userLogger = new CapturingLogger<UserService>();
        var users = new UserService(
            env.Context,
            new BcryptPasswordHasher(),
            userLogger,
            env.Audit,
            env.Access,
            new FakeJwtService(),
            env.Notifications);
        var ban = await users.BanUserAsync(
            target.Id,
            new BanRequestDto { Reason = banSecretReason },
            new[]
            {
                new UploadedBanEvidence(
                    "proof.txt", "text/plain", evidenceBytes.Length, "hash",
                    Encoding.UTF8.GetBytes(evidenceBytes))
            },
            "admin",
            CancellationToken.None,
            viaTelegram: true);
        Assert.True(ban.Success, ban.Error);
        var userLogs = string.Join("\n", userLogger.Entries);
        Assert.DoesNotContain(banSecretReason, userLogs);
        Assert.DoesNotContain(evidenceBytes, userLogs);

        // ServerChatService: chat message text is never logged.
        const string chatSecret = "CHAT_MESSAGE_SECRET_450";
        var server = new ServerManifest
        {
            ServerName = "Main",
            AppVersion = "1.21.1",
            LoaderType = "neoforge",
            IpAddress = "127.0.0.1",
            IsActive = true
        };
        env.Context.ServerManifests.Add(server);
        await env.Context.SaveChangesAsync();
        var chatLogger = new CapturingLogger<ServerChatService>();
        var chat = new ServerChatService(
            env.Context, OptionsFactory.Create(new ServerChatOptions { Enabled = true, MaxMessageLength = 1000 }), chatLogger);
        Assert.True(await chat.AddAsync(new ServerChatIngestDto
        {
            ServerId = server.Id,
            PlayerName = "Steve",
            Message = chatSecret,
            SentAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        }));
        var chatLogs = string.Join("\n", chatLogger.Entries);
        Assert.DoesNotContain(chatSecret, chatLogs);

        // TelegramSupportService: support message text is never logged.
        const string supportSecret = "SUPPORT_MESSAGE_SECRET_450";
        var supportLogger = new CapturingLogger<TelegramSupportService>();
        var supportOptions = OptionsFactory.Create(new TelegramBotOptions
        {
            Enabled = true,
            NotificationsEnabled = true,
            Username = "UnderMineBot",
            InternalToken = "INTERNAL_TOKEN_FOR_SUPPORT_TEST_012345"
        });
        var support = new TelegramSupportService(
            env.Context, env.Cache, env.Access, env.Permissions, supportOptions, env.Audit, supportLogger);
        var ticket = await support.CreateTicketAsync(new SupportCreateTicketRequestDto
        {
            TelegramId = 4551,
            TelegramUsername = "support_tg",
            MessageText = supportSecret,
            HasAttachment = false
        });
        Assert.True(ticket.TicketId > 0);
        var supportLogs = string.Join("\n", supportLogger.Entries);
        Assert.DoesNotContain(supportSecret, supportLogs);

        // TelegramVerificationService: raw link token, issued code and internal token are not logged.
        const string internalToken = "INTERNAL_SECRET_TOKEN_FOR_VERIFY_0123456789";
        var verifyLogger = new CapturingLogger<TelegramVerificationService>();
        var verifyOptions = OptionsFactory.Create(new TelegramBotOptions
        {
            Enabled = true,
            VerificationRequired = true,
            Username = "UnderMineBot",
            InternalToken = internalToken,
            ChallengeTtlMinutes = 15,
            CodeTtlMinutes = 10,
            MaxCodeAttempts = 5,
            ResendCooldownSeconds = 0
        });
        var verification = new TelegramVerificationService(
            env.Context, verifyOptions, env.Users, verifyLogger, env.Access);
        var verifyUser = new UnderMineApi.Domain.Entities.UserAccount
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Username = "verify_target",
            RealName = "Verify Target",
            HashPassword = "x",
            RegDate = 1_700_000_000,
            Role = "user",
            TelegramId = null,
            Stats = new UserData()
        };
        env.Context.McAuthAccounts.Add(verifyUser);
        await env.Context.SaveChangesAsync();
        var challenge = await verification.StartLinkAsync(verifyUser.Id, "203.0.113.55");
        Assert.True(challenge.Success, challenge.Error);
        var rawLinkToken = ExtractStartPayload(challenge.Challenge!.BotLink);
        var issued = await verification.IssueCodeAsync(rawLinkToken, 4599, "verify_tg");
        Assert.True(issued.Success, issued.Error);
        Assert.False(string.IsNullOrWhiteSpace(issued.Code));
        var verifyLogs = string.Join("\n", verifyLogger.Entries);
        Assert.DoesNotContain(rawLinkToken, verifyLogs);
        Assert.DoesNotContain(issued.Code!, verifyLogs);
        Assert.DoesNotContain(internalToken, verifyLogs);

        // TelegramNotificationService: notification payload (IP/username) is not logged.
        const string secretIp = "203.0.113.88";
        var notificationLogger = new CapturingLogger<TelegramNotificationService>();
        var notificationOptions = OptionsFactory.Create(new TelegramBotOptions
        {
            Enabled = true,
            NotificationsEnabled = true,
            Username = "UnderMineBot",
            InternalToken = "INTERNAL_TOKEN_FOR_NOTIFY_TEST_012345"
        });
        var notifications = new TelegramNotificationService(
            env.Context, notificationOptions, env.Permissions, notificationLogger);
        await notifications.NotifyLoginNewIpAsync(target, secretIp, 1_700_000_000);
        var notificationLogs = string.Join("\n", notificationLogger.Entries);
        Assert.DoesNotContain(secretIp, notificationLogs);

        // InternalTelegramAdminController: ban reason and evidence metadata are logged as counts only.
        var controllerLogger = new CapturingLogger<InternalTelegramAdminController>();
        var controller = new InternalTelegramAdminController(
            env.AdminAccess,
            env.Users,
            env.Evidence,
            env.Reports,
            env.Chat,
            env.Maintenance,
            env.Cache,
            OptionsFactory.Create(new ServerChatOptions { Enabled = true }),
            controllerLogger);
        var controllerEvidenceBytes = Encoding.UTF8.GetBytes("CONTROLLER_EVIDENCE_BYTES_450");
        var banResult = await controller.BanUser(
            target.Id,
            new TelegramAdminBanRequestDto
            {
                ActorTelegramId = 4502,
                Reason = "CONTROLLER_BAN_REASON_SECRET_450"
            },
            new List<IFormFile>
            {
                new FormFile(
                    new MemoryStream(controllerEvidenceBytes),
                    0, controllerEvidenceBytes.Length, "evidence", "proof.txt")
            },
            CancellationToken.None);
        Assert.IsType<OkObjectResult>(banResult);
        var controllerLogs = string.Join("\n", controllerLogger.Entries);
        Assert.DoesNotContain("CONTROLLER_BAN_REASON_SECRET_450", controllerLogs);
        Assert.DoesNotContain("CONTROLLER_EVIDENCE_BYTES_450", controllerLogs);
        Assert.DoesNotContain("proof.txt", controllerLogs);
    }

    private static async Task<string> ExportDefaultRegistryAsync()
    {
        using var stream = new MemoryStream();
        await Prometheus.Metrics.DefaultRegistry.CollectAndExportAsTextAsync(stream, CancellationToken.None);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void AssertGauge(string body, string name, double expected)
    {
        foreach (var line in body.Split('\n'))
        {
            if (!line.StartsWith(name + " ", StringComparison.Ordinal))
                continue;
            var value = line[(name.Length + 1)..].Trim();
            Assert.Equal(expected, double.Parse(value, System.Globalization.CultureInfo.InvariantCulture));
            return;
        }
        Assert.Fail($"Metric {name} not found in exposition");
    }

    private static string ExtractStartPayload(string botLink)
    {
        var query = new Uri(botLink).Query.TrimStart('?');
        var start = query
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .First(part => part.StartsWith("start=", StringComparison.Ordinal));
        return Uri.UnescapeDataString(start["start=".Length..]);
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(new OkHttpMessageHandler());
    }

    private sealed class OkHttpMessageHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
    }
}
