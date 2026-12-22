using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UnderMineApi.Data;
using UnderMineApi.Domain.Entities;
using UnderMineApi.DTOs;
using UnderMineApi.Models;
using UnderMineApi.Options;
using UnderMineApi.Services;
using UnderMineApi.Services.Telegram;

namespace UnderMineApi.Tests;

internal sealed class ApplicationTestEnvironment : IDisposable
{
    public SqliteConnection Connection { get; }
    public AppDbContext Context { get; }
    public ServiceProvider Services { get; }
    public ConfigCacheService Cache { get; }
    public AdminAuditService Audit { get; }
    public AccessGateService AccessGate { get; }
    public PermissionService Permissions { get; }
    public TelegramNotificationService Notifications { get; }
    public ApplicationCampaignService Campaigns { get; }
    public ApplicationService Applications { get; }
    public TelegramBotOptions BotOptions { get; }

    public ApplicationTestEnvironment(
        bool notificationsEnabled = true,
        long? adminAlertChatId = 900001)
    {
        Connection = new SqliteConnection("DataSource=:memory:");
        Connection.Open();

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(Connection)
            .Options;
        Context = new AppDbContext(options);
        Context.Database.EnsureCreated();

        var serviceCollection = new ServiceCollection();
        serviceCollection.AddLogging();
        serviceCollection.AddDbContext<AppDbContext>(db => db.UseSqlite(Connection));
        Services = serviceCollection.BuildServiceProvider();

        var scopeFactory = Services.GetRequiredService<IServiceScopeFactory>();
        Cache = new ConfigCacheService(scopeFactory, NullLogger<ConfigCacheService>.Instance);
        Audit = new AdminAuditService(
            Context,
            NullLogger<AdminAuditService>.Instance,
            new HttpContextAccessor());
        AccessGate = new AccessGateService(
            Context,
            Cache,
            Audit,
            NullLogger<AccessGateService>.Instance);

        var memoryCache = new MemoryCache(new MemoryCacheOptions());
        Permissions = new PermissionService(
            Context,
            memoryCache,
            NullLogger<PermissionService>.Instance);

        BotOptions = new TelegramBotOptions
        {
            Enabled = true,
            VerificationRequired = false,
            Username = "undermine_test_bot",
            InternalToken = new string('x', 40),
            NotificationsEnabled = notificationsEnabled,
            AdminAlertChatId = adminAlertChatId
        };

        Notifications = new TelegramNotificationService(
            Context,
            Microsoft.Extensions.Options.Options.Create(BotOptions),
            Permissions,
            NullLogger<TelegramNotificationService>.Instance);
        Campaigns = new ApplicationCampaignService(
            Context,
            Audit,
            NullLogger<ApplicationCampaignService>.Instance);
        Applications = new ApplicationService(
            Context,
            NullLogger<ApplicationService>.Instance,
            Notifications);
    }

    public async Task SetAccessGateAsync(
        bool enabled,
        bool protectDownloads = true,
        bool protectCleanArchives = true,
        string? message = null,
        IEnumerable<string>? defaultPermissions = null)
    {
        await AccessGate.UpdateSettingsAsync(new AccessGateSettingsUpdateDto
        {
            Enabled = enabled,
            ProtectDownloads = protectDownloads,
            ProtectCleanArchives = protectCleanArchives,
            DefaultPermissions = (defaultPermissions ?? Array.Empty<string>()).ToList(),
            Message = message ?? AccessGateDefaults.DefaultMessage
        }, "admin");
    }

    public async Task<UserAccount> SeedUserAsync(
        string username,
        string role = "user",
        long? telegramId = null,
        bool verified = true)
    {
        var user = new UserAccount
        {
            Username = username.ToLowerInvariant(),
            RealName = username,
            HashPassword = BCrypt.Net.BCrypt.HashPassword("secret123"),
            Uuid = GetUuid.GetOfflineUuid(username).ToString(),
            Role = role,
            TelegramId = telegramId,
            TelegramUsername = telegramId.HasValue ? username : null,
            IsTelegramVerified = verified,
            RegDate = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Stats = new UserData()
        };
        Context.McAuthAccounts.Add(user);
        await Context.SaveChangesAsync();
        return user;
    }

    public async Task BanUserAsync(UserAccount user, string reason = "test")
    {
        Context.UserBans.Add(new UserBans
        {
            UserId = user.Id,
            IsActive = true,
            Reason = reason,
            BannedBy = "admin",
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        });
        await Context.SaveChangesAsync();
    }

    public async Task<ApplicationCampaign> SeedCampaignAsync(
        string slug = "beta",
        string status = ApplicationCampaignStatuses.Open,
        bool grantsAccess = true,
        bool requireLinkedAccount = false,
        int? maxApproved = null,
        bool allowResubmitAfterReject = false,
        int resubmitCooldownHours = 0,
        DateTimeOffset? startsAt = null,
        DateTimeOffset? endsAt = null,
        string kind = ApplicationCampaignKinds.Recruitment,
        string? completionMessage = null,
        bool announceOnOpen = false,
        List<long>? announcementChatIds = null,
        string? announcementText = null,
        DateTimeOffset? announcedAt = null)
    {
        var now = DateTimeOffset.UtcNow;
        var campaign = new ApplicationCampaign
        {
            Slug = slug,
            Title = "Beta access",
            Status = status,
            Kind = kind,
            GrantsAccess = grantsAccess,
            RequireLinkedAccount = requireLinkedAccount,
            MaxApproved = maxApproved,
            AllowResubmitAfterReject = allowResubmitAfterReject,
            ResubmitCooldownHours = resubmitCooldownHours,
            CompletionMessage = completionMessage,
            AnnounceOnOpen = announceOnOpen,
            AnnouncementChatIdsJson = announcementChatIds == null
                ? null
                : JsonSerializer.Serialize(announcementChatIds),
            AnnouncementText = announcementText,
            AnnouncedAt = announcedAt,
            StartsAt = startsAt,
            EndsAt = endsAt,
            CreatedAt = now,
            UpdatedAt = now,
            CreatedBy = "admin"
        };
        Context.ApplicationCampaigns.Add(campaign);
        await Context.SaveChangesAsync();
        return campaign;
    }

    public async Task<ApplicationQuestion> SeedQuestionAsync(
        ApplicationCampaign campaign,
        string title,
        string type,
        string configJson,
        bool required = true,
        int sortOrder = 0,
        bool active = true)
    {
        var question = new ApplicationQuestion
        {
            CampaignId = campaign.Id,
            SortOrder = sortOrder,
            Title = title,
            QuestionType = type,
            IsRequired = required,
            IsActive = active,
            ConfigJson = configJson
        };
        Context.ApplicationQuestions.Add(question);
        await Context.SaveChangesAsync();
        return question;
    }

    public static string Config(object value) => JsonSerializer.Serialize(value);

    public static ControllerContext ControllerContextFor(string actor, string role = "admin", long? userId = null)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.Name, actor),
            new(ClaimTypes.Role, role)
        };
        if (userId.HasValue)
            claims.Add(new Claim("UserId", userId.Value.ToString()));

        return new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test"))
            }
        };
    }

    public void Dispose()
    {
        Context.Dispose();
        Services.Dispose();
        Connection.Dispose();
    }
}
