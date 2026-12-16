using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OptionsFactory = Microsoft.Extensions.Options.Options;
using UnderMineApi.Data;
using UnderMineApi.Domain.Entities;
using UnderMineApi.DTOs;
using UnderMineApi.Middleware;
using UnderMineApi.Models;
using UnderMineApi.Options;
using UnderMineApi.Services;
using UnderMineApi.Services.Interfaces;
using UnderMineApi.Services.Security;
using UnderMineApi.Services.Telegram;
using Xunit;

namespace UnderMineApi.Tests;

public class TelegramSupportTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly ServiceProvider _provider;
    private readonly AppDbContext _context;
    private readonly ConfigCacheService _cache;
    private readonly AdminAuditService _audit;
    private readonly FakeAccessService _access = new();
    private readonly FakePermissionService _permissions = new();

    public TelegramSupportTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(options => options.UseSqlite(_connection));
        _provider = services.BuildServiceProvider();

        _context = _provider.GetRequiredService<AppDbContext>();
        _context.Database.EnsureCreated();

        _cache = new ConfigCacheService(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ConfigCacheService>.Instance);
        _audit = new AdminAuditService(
            _context,
            NullLogger<AdminAuditService>.Instance,
            new HttpContextAccessor());
    }

    public void Dispose()
    {
        _context.Dispose();
        _provider.Dispose();
        _connection.Dispose();
    }

    private TelegramSupportService CreateService(TelegramBotOptions? options = null) =>
        new(
            _context,
            _cache,
            _access,
            _permissions,
            OptionsFactory.Create(options ?? new TelegramBotOptions()),
            _audit,
            NullLogger<TelegramSupportService>.Instance);

    private async Task<UserAccount> SeedUserAsync(
        string username,
        long? telegramId = null,
        string role = "user",
        long playTime = 0)
    {
        var user = new UserAccount
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Username = username,
            RealName = username,
            HashPassword = "x",
            RegDate = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Role = role,
            TelegramId = telegramId,
            IsTelegramVerified = true,
            Stats = new UserData { PlayTime = playTime }
        };
        _context.McAuthAccounts.Add(user);
        await _context.SaveChangesAsync();
        return user;
    }

    private void SetSnapshot(UserAccount user, string? roleOverride = null, bool banned = false)
    {
        _access.Snapshots[user.Id] = new UserAccessSnapshot(
            true,
            roleOverride ?? user.Role,
            0,
            banned
                ? new BanStatus(true, "cheating", null, "root")
                : BanStatus.NotBanned);
    }

    [Fact]
    public async Task CreateTicket_Unlinked_ReturnsLinkedFalseAndStoresMessage()
    {
        await _cache.RefreshCacheAsync();
        var service = CreateService();

        var response = await service.CreateTicketAsync(new SupportCreateTicketRequestDto
        {
            TelegramId = 5001,
            TelegramUsername = "new_user",
            MessageText = "  Need help with launcher  ",
            HasAttachment = true
        });

        Assert.True(response.TicketId > 0);
        Assert.Equal("open", response.Status);
        Assert.False(response.User.Linked);
        Assert.Null(response.User.UserId);

        var ticket = await _context.SupportTickets.AsNoTracking().Include(t => t.Messages).SingleAsync();
        Assert.Null(ticket.UserId);
        Assert.Equal("new_user", ticket.TelegramUsername);
        Assert.Equal(1, ticket.ConsecutiveUserMessages);
        var message = Assert.Single(ticket.Messages);
        Assert.Equal(SupportSenderRoles.User, message.SenderRole);
        Assert.Equal("Need help with launcher", message.MessageText);
        Assert.True(message.HasAttachment);
        Assert.True(message.Delivered);

        var status = await service.GetStatusAsync(5001);
        Assert.True(status.SupportEnabled);
        Assert.Equal(response.TicketId, status.OpenTicketId);
        Assert.Equal(0, status.CooldownSecondsLeft);
    }

    [Fact]
    public async Task CreateTicket_LinkedBannedProfile_IsAllowedAndShowsBan()
    {
        var user = await SeedUserAsync("steve", telegramId: 6001, playTime: 45000);
        _context.UserBans.Add(new UserBans
        {
            UserId = user.Id,
            Reason = "cheating",
            BannedBy = "root",
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeSeconds(),
            IsActive = true
        });
        await _context.SaveChangesAsync();
        await _cache.RefreshCacheAsync();

        var response = await CreateService().CreateTicketAsync(new SupportCreateTicketRequestDto
        {
            TelegramId = 6001,
            TelegramUsername = "steve_tg",
            MessageText = "Appeal my ban please"
        });

        Assert.True(response.User.Linked);
        Assert.Equal(user.Id, response.User.UserId);
        Assert.Equal("steve", response.User.Username);
        Assert.Equal("user", response.User.Role);
        Assert.Equal(45000, response.User.PlayTime);
        Assert.True(response.User.IsBanned);
        Assert.Equal("cheating", response.User.BanReason);
        Assert.NotNull(response.User.BanExpiresAt);

        var ticket = await _context.SupportTickets.AsNoTracking().SingleAsync();
        Assert.Equal(user.Id, ticket.UserId);
    }

    [Fact]
    public async Task CreateTicket_EnforcesSingleOpenTicketCooldownAndSupportEnabled()
    {
        await _cache.RefreshCacheAsync();
        var service = CreateService(new TelegramBotOptions { SupportNewTicketCooldownSeconds = 300 });
        var admin = await SeedUserAsync("admin", telegramId: 7001, role: "admin");
        SetSnapshot(admin);

        var created = await service.CreateTicketAsync(new SupportCreateTicketRequestDto
        {
            TelegramId = 6100,
            MessageText = "First message"
        });

        var openError = await Assert.ThrowsAsync<SupportTicketException>(() =>
            service.CreateTicketAsync(new SupportCreateTicketRequestDto
            {
                TelegramId = 6100,
                MessageText = "Second message"
            }));
        Assert.Equal(409, openError.StatusCode);
        Assert.Equal("TICKET_ALREADY_OPEN", openError.ErrorCode);
        Assert.Equal(created.TicketId, openError.Extra!["openTicketId"]);

        await service.CloseTicketAsync(created.TicketId, new SupportCloseRequestDto { ActorTelegramId = 7001 });

        var status = await service.GetStatusAsync(6100);
        Assert.True(status.CooldownSecondsLeft > 0);
        Assert.Null(status.OpenTicketId);

        var cooldownError = await Assert.ThrowsAsync<SupportTicketException>(() =>
            service.CreateTicketAsync(new SupportCreateTicketRequestDto
            {
                TelegramId = 6100,
                MessageText = "Third message"
            }));
        Assert.Equal(429, cooldownError.StatusCode);
        Assert.Equal("SUPPORT_COOLDOWN", cooldownError.ErrorCode);
        Assert.True((int)cooldownError.Extra!["retryAfterSeconds"]! > 0);

        var ticket = await _context.SupportTickets.SingleAsync(t => t.Id == created.TicketId);
        ticket.ClosedAt = DateTimeOffset.UtcNow.AddSeconds(-301);
        await _context.SaveChangesAsync();
        Assert.Equal(0, (await service.GetStatusAsync(6100)).CooldownSecondsLeft);

        var setting = await _context.GlobalSettings.SingleAsync(s => s.Key == "SupportEnabled");
        setting.Value = "false";
        await _context.SaveChangesAsync();
        await _cache.RefreshCacheAsync();

        var disabledStatus = await service.GetStatusAsync(6100);
        Assert.False(disabledStatus.SupportEnabled);
        var disabledError = await Assert.ThrowsAsync<SupportTicketException>(() =>
            service.CreateTicketAsync(new SupportCreateTicketRequestDto
            {
                TelegramId = 6100,
                MessageText = "Blocked message"
            }));
        Assert.Equal(503, disabledError.StatusCode);
        Assert.Equal("SUPPORT_DISABLED", disabledError.ErrorCode);
    }

    [Fact]
    public async Task AppendUserMessage_LimitReopensAnsweredTicketAndValidates()
    {
        await _cache.RefreshCacheAsync();
        var admin = await SeedUserAsync("admin", telegramId: 7002, role: "admin");
        SetSnapshot(admin);
        var service = CreateService();
        var created = await service.CreateTicketAsync(new SupportCreateTicketRequestDto
        {
            TelegramId = 6200,
            TelegramUsername = "player",
            MessageText = "Initial request"
        });

        var reply = await service.AddAdminReplyAsync(created.TicketId, new SupportAdminReplyRequestDto
        {
            ActorTelegramId = 7002,
            MessageText = "Try restarting"
        });
        Assert.Equal("answered", reply.Status);
        Assert.Equal(0, (await _context.SupportTickets.AsNoTracking().SingleAsync()).ConsecutiveUserMessages);

        var first = await service.AppendUserMessageAsync(created.TicketId, new SupportUserMessageRequestDto
        {
            TelegramId = 6200,
            MessageText = "It still fails"
        });
        Assert.Equal("open", first.Status);
        Assert.Equal(1, first.ConsecutiveUserMessages);
        Assert.Equal(created.TicketId, first.TicketId);

        var second = await service.AppendUserMessageAsync(created.TicketId, new SupportUserMessageRequestDto
        {
            TelegramId = 6200,
            MessageText = "Second addition"
        });
        var third = await service.AppendUserMessageAsync(created.TicketId, new SupportUserMessageRequestDto
        {
            TelegramId = 6200,
            MessageText = "Third addition"
        });
        Assert.Equal(2, second.ConsecutiveUserMessages);
        Assert.Equal(3, third.ConsecutiveUserMessages);

        var tooMany = await Assert.ThrowsAsync<SupportTicketException>(() =>
            service.AppendUserMessageAsync(created.TicketId, new SupportUserMessageRequestDto
            {
                TelegramId = 6200,
                MessageText = "Fourth addition"
            }));
        Assert.Equal(429, tooMany.StatusCode);
        Assert.Equal("TOO_MANY_CONSECUTIVE_MESSAGES", tooMany.ErrorCode);

        var shortMessage = await Assert.ThrowsAsync<SupportTicketException>(() =>
            service.AppendUserMessageAsync(created.TicketId, new SupportUserMessageRequestDto
            {
                TelegramId = 6200,
                MessageText = "hey"
            }));
        Assert.Equal("INVALID_MESSAGE", shortMessage.ErrorCode);

        var foreign = await Assert.ThrowsAsync<SupportTicketException>(() =>
            service.AppendUserMessageAsync(created.TicketId, new SupportUserMessageRequestDto
            {
                TelegramId = 9999,
                MessageText = "Not my ticket"
            }));
        Assert.Equal(403, foreign.StatusCode);
        Assert.Equal("FORBIDDEN", foreign.ErrorCode);

        await service.AddAdminReplyAsync(created.TicketId, new SupportAdminReplyRequestDto
        {
            ActorTelegramId = 7002,
            MessageText = "Closing soon"
        });
        await service.CloseTicketAsync(created.TicketId, new SupportCloseRequestDto { ActorTelegramId = 7002 });
        var closed = await Assert.ThrowsAsync<SupportTicketException>(() =>
            service.AppendUserMessageAsync(created.TicketId, new SupportUserMessageRequestDto
            {
                TelegramId = 6200,
                MessageText = "Too late message"
            }));
        Assert.Equal(409, closed.StatusCode);
        Assert.Equal("TICKET_ALREADY_CLOSED", closed.ErrorCode);
    }

    [Fact]
    public async Task AdminEndpoints_EnforceLinkedUnbannedPermissionAndAudit()
    {
        await _cache.RefreshCacheAsync();
        var admin = await SeedUserAsync("admin", telegramId: 7100, role: "admin");
        var moderator = await SeedUserAsync("moder", telegramId: 7101, role: "moderator");
        var bannedAdmin = await SeedUserAsync("banned_admin", telegramId: 7102, role: "admin");
        var player = await SeedUserAsync("player", telegramId: 6201, role: "user");
        var regular = await SeedUserAsync("regular", telegramId: 7103, role: "user");
        SetSnapshot(admin);
        SetSnapshot(moderator);
        SetSnapshot(bannedAdmin, banned: true);
        SetSnapshot(regular);
        _permissions.Permissions[Roles.Moderator] = new HashSet<string> { Permissions.ReportsManage };
        _permissions.Permissions[Roles.User] = new HashSet<string>();
        _permissions.Permissions[Roles.Admin] = new HashSet<string> { Permissions.ReportsManage };

        var service = CreateService();
        var created = await service.CreateTicketAsync(new SupportCreateTicketRequestDto
        {
            TelegramId = 6201,
            TelegramUsername = "player_tg",
            MessageText = "Help me please",
            HasAttachment = true
        });

        var ticket = await service.GetTicketAsync(created.TicketId, 7100);
        Assert.Equal(6201, ticket.TelegramId);
        Assert.Equal("player_tg", ticket.TelegramUsername);
        Assert.True(ticket.User.Linked);
        Assert.Equal(player.Id, ticket.User.UserId);
        Assert.Single(ticket.Messages);
        Assert.True(ticket.Messages[0].HasAttachment);

        var unlinked = await Assert.ThrowsAsync<SupportTicketException>(() =>
            service.GetTicketAsync(created.TicketId, 9999));
        Assert.Equal(404, unlinked.StatusCode);
        Assert.Equal("USER_NOT_FOUND", unlinked.ErrorCode);

        var banned = await Assert.ThrowsAsync<SupportTicketException>(() =>
            service.GetTicketAsync(created.TicketId, 7102));
        Assert.Equal(403, banned.StatusCode);
        Assert.Equal("ACCOUNT_BANNED", banned.ErrorCode);

        var forbidden = await Assert.ThrowsAsync<SupportTicketException>(() =>
            service.GetTicketAsync(created.TicketId, 7103));
        Assert.Equal(403, forbidden.StatusCode);
        Assert.Equal("FORBIDDEN", forbidden.ErrorCode);

        var moderatorReply = await service.AddAdminReplyAsync(created.TicketId, new SupportAdminReplyRequestDto
        {
            ActorTelegramId = 7101,
            MessageText = "Moderator answer"
        });
        Assert.Equal(created.TicketId, moderatorReply.TicketId);
        Assert.Equal("moder", moderatorReply.LastAdminName);
        Assert.Equal(6201, moderatorReply.UserTelegramId);

        await service.CloseTicketAsync(created.TicketId, new SupportCloseRequestDto { ActorTelegramId = 7100 });

        var audits = await _context.AdminAudits.AsNoTracking().OrderBy(a => a.Id).ToListAsync();
        Assert.Equal(2, audits.Count);
        Assert.Equal("support_admin_reply", audits[0].Action);
        Assert.Equal("moder", audits[0].Actor);
        Assert.Equal(created.TicketId, audits[0].TargetId);
        Assert.StartsWith("via=telegram;", audits[0].Details);
        Assert.DoesNotContain("Moderator answer", audits[0].Details);
        Assert.Equal("support_ticket_close", audits[1].Action);
        Assert.Equal("admin", audits[1].Actor);
        Assert.StartsWith("via=telegram;", audits[1].Details);
    }

    [Fact]
    public async Task GroupMessageDeliveryAndClose_WorkAndUpdateDeliveryWithoutAudit()
    {
        await _cache.RefreshCacheAsync();
        var admin = await SeedUserAsync("admin", telegramId: 7200, role: "admin");
        SetSnapshot(admin);
        _permissions.Permissions[Roles.Admin] = new HashSet<string> { Permissions.ReportsManage };
        var service = CreateService();
        var created = await service.CreateTicketAsync(new SupportCreateTicketRequestDto
        {
            TelegramId = 6300,
            MessageText = "Initial support message"
        });

        var group = await service.SetGroupMessageAsync(created.TicketId, new SupportGroupMessageUpdateDto
        {
            GroupChatId = -10012345,
            GroupMessageId = 77
        });
        Assert.Equal(created.TicketId, group.TicketId);
        Assert.Equal(-10012345, group.GroupChatId);
        Assert.Equal(77, group.GroupMessageId);

        var reply = await service.AddAdminReplyAsync(created.TicketId, new SupportAdminReplyRequestDto
        {
            ActorTelegramId = 7200,
            MessageText = "Try this fix",
            HasAttachment = true,
            Delivered = true
        });
        Assert.Equal("answered", reply.Status);
        Assert.Equal(77, reply.GroupMessageId);
        var auditCount = await _context.AdminAudits.CountAsync();

        var updated = await service.UpdateDeliveryAsync(
            created.TicketId,
            reply.MessageId,
            new SupportDeliveryUpdateDto { ActorTelegramId = 7200, Delivered = false });
        Assert.False(updated.Delivered);
        Assert.Equal(auditCount, await _context.AdminAudits.CountAsync());

        var stored = await _context.SupportTicketMessages.AsNoTracking().SingleAsync(m => m.Id == reply.MessageId);
        Assert.False(stored.Delivered);

        var close = await service.CloseTicketAsync(created.TicketId, new SupportCloseRequestDto
        {
            ActorTelegramId = 7200
        });
        Assert.Equal("closed", close.Status);
        Assert.Equal(6300, close.UserTelegramId);
        Assert.Equal(77, close.GroupMessageId);

        var again = await Assert.ThrowsAsync<SupportTicketException>(() =>
            service.CloseTicketAsync(created.TicketId, new SupportCloseRequestDto { ActorTelegramId = 7200 }));
        Assert.Equal(409, again.StatusCode);
        Assert.Equal("TICKET_ALREADY_CLOSED", again.ErrorCode);
    }

    [Fact]
    public async Task Cleanup_RemovesOldClosedTicketsAndMessages()
    {
        var now = DateTime.UtcNow;
        var oldClosed = new SupportTicket
        {
            TelegramId = 1,
            Status = SupportTicketStatuses.Closed,
            CreatedAt = new DateTimeOffset(now.AddDays(-120)),
            UpdatedAt = new DateTimeOffset(now.AddDays(-120)),
            ClosedAt = new DateTimeOffset(now.AddDays(-100)),
            ConsecutiveUserMessages = 0
        };
        oldClosed.Messages.Add(new SupportTicketMessage
        {
            SenderRole = SupportSenderRoles.User,
            SenderTelegramId = 1,
            MessageText = "old",
            Delivered = true,
            CreatedAt = new DateTimeOffset(now.AddDays(-120))
        });
        var recentClosed = new SupportTicket
        {
            TelegramId = 2,
            Status = SupportTicketStatuses.Closed,
            CreatedAt = new DateTimeOffset(now.AddDays(-20)),
            UpdatedAt = new DateTimeOffset(now.AddDays(-20)),
            ClosedAt = new DateTimeOffset(now.AddDays(-10)),
            ConsecutiveUserMessages = 0
        };
        var oldOpen = new SupportTicket
        {
            TelegramId = 3,
            Status = SupportTicketStatuses.Open,
            CreatedAt = new DateTimeOffset(now.AddDays(-200)),
            UpdatedAt = new DateTimeOffset(now.AddDays(-200)),
            ConsecutiveUserMessages = 1
        };
        _context.SupportTickets.AddRange(oldClosed, recentClosed, oldOpen);
        await _context.SaveChangesAsync();

        var result = await TelegramVerificationCleanupService.CleanupAsync(
            _context,
            verificationRequired: false,
            unverifiedAccountRetentionHours: 24,
            nowUtc: now,
            supportRetentionDays: 90);

        Assert.Equal(1, result.SupportTickets);
        Assert.Equal(2, await _context.SupportTickets.CountAsync());
        Assert.Equal(0, await _context.SupportTicketMessages.CountAsync());
        Assert.NotNull(await _context.SupportTickets.FindAsync(recentClosed.Id));
        Assert.NotNull(await _context.SupportTickets.FindAsync(oldOpen.Id));

        var disabled = await TelegramVerificationCleanupService.CleanupAsync(
            _context,
            verificationRequired: false,
            unverifiedAccountRetentionHours: 24,
            nowUtc: now,
            supportRetentionDays: 0);
        Assert.Equal(0, disabled.SupportTickets);
    }

    [Fact]
    public async Task ApiLockMiddleware_AllowsSupportOnlyWhenConfigured()
    {
        await _cache.RefreshCacheAsync();
        _cache.IsApiLocked = true;
        _cache.SupportAllowDuringMaintenance = true;

        var nextCalled = 0;
        var middleware = new ApiLockMiddleware(
            _ => { nextCalled++; return Task.CompletedTask; },
            NullLogger<ApiLockMiddleware>.Instance);

        async Task<(int Next, int Status)> Invoke(string path, bool allow)
        {
            _cache.SupportAllowDuringMaintenance = allow;
            nextCalled = 0;
            var context = new DefaultHttpContext();
            context.Request.Path = path;
            context.Request.Method = "GET";
            context.Response.Body = new MemoryStream();
            await middleware.InvokeAsync(context, _cache);
            var status = context.Response.StatusCode;
            if (nextCalled > 0)
                status = StatusCodes.Status200OK;
            return (nextCalled, status);
        }

        var allowed = await Invoke("/api/internal/v1/telegram/support/status", true);
        Assert.Equal(1, allowed.Next);

        var blocked = await Invoke("/api/internal/v1/telegram/support/status", false);
        Assert.Equal(0, blocked.Next);
        Assert.Equal(503, blocked.Status);

        var otherApi = await Invoke("/api/v1.0/servers", true);
        Assert.Equal(0, otherApi.Next);
        Assert.Equal(503, otherApi.Status);

        var adminBypass = await Invoke("/api/v1.0/admin/downloads", true);
        Assert.Equal(0, adminBypass.Next);
    }

    private sealed class FakeAccessService : IUserAccessService
    {
        public Dictionary<long, UserAccessSnapshot> Snapshots { get; } = new();

        public Task<UserAccessSnapshot> GetSnapshotAsync(long userId, CancellationToken ct = default) =>
            Task.FromResult(Snapshots.TryGetValue(userId, out var snapshot)
                ? snapshot
                : UserAccessSnapshot.Missing);

        public void Invalidate(long userId)
        {
        }
    }

    private sealed class FakePermissionService : IPermissionService
    {
        public Dictionary<string, HashSet<string>> Permissions { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Task<IReadOnlySet<string>> GetPermissionsAsync(
            string role, CancellationToken cancellationToken = default)
        {
            var set = Permissions.TryGetValue(role, out var granted)
                ? granted
                : new HashSet<string>();
            return Task.FromResult<IReadOnlySet<string>>(set);
        }

        public Task<bool> HasPermissionAsync(
            string role, string permission, CancellationToken cancellationToken = default)
        {
            if (string.Equals(role, Roles.Admin, StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(true);
            return Task.FromResult(
                Permissions.TryGetValue(role, out var granted) && granted.Contains(permission));
        }

        public Task<bool> HasAnyPermissionAsync(
            string role, IEnumerable<string> permissions, CancellationToken cancellationToken = default) =>
            Task.FromResult(Permissions.TryGetValue(role, out var granted) && permissions.Any(granted.Contains));

        public Task<(bool Success, string? Error)> SetRolePermissionsAsync(
            string role, IEnumerable<string> permissions, CancellationToken cancellationToken = default) =>
            Task.FromResult((true, (string?)null));

        public void Invalidate()
        {
        }
    }
}
