using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using OptionsFactory = Microsoft.Extensions.Options.Options;
using UnderMineApi.Controllers;
using UnderMineApi.Data;
using UnderMineApi.Domain.Entities;
using UnderMineApi.DTOs;
using UnderMineApi.Models;
using UnderMineApi.Options;
using UnderMineApi.Services;
using UnderMineApi.Services.Interfaces;
using UnderMineApi.Services.PasswordHasher;
using UnderMineApi.Services.Telegram;
using Xunit;

namespace UnderMineApi.Tests;

public class TelegramStage1CTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly AppDbContext _context;
    private readonly ConfigurableAccessService _access = new();
    private readonly UserService _userService;
    private readonly TelegramVerificationService _telegram;

    public TelegramStage1CTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        _context.Database.EnsureCreated();

        var options = new TelegramBotOptions
        {
            Enabled = true,
            VerificationRequired = true,
            Username = "UnderMineBot",
            InternalToken = "01234567890123456789012345678901"
        };
        _options = options;

        _userService = new UserService(
            _context,
            new BcryptPasswordHasher(),
            NullLogger<UserService>.Instance,
            new AdminAuditService(
                _context,
                NullLogger<AdminAuditService>.Instance,
                new HttpContextAccessor()),
            _access,
            new FakeJwtService());

        _telegram = new TelegramVerificationService(
            _context,
            OptionsFactory.Create(_options),
            _userService,
            NullLogger<TelegramVerificationService>.Instance,
            _access);
    }

    private readonly TelegramBotOptions _options;

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    private TelegramVerificationService CreateService(bool verificationRequired, bool enabled = true)
    {
        var options = new TelegramBotOptions
        {
            Enabled = enabled,
            VerificationRequired = verificationRequired,
            Username = "UnderMineBot",
            InternalToken = "01234567890123456789012345678901"
        };
        return new TelegramVerificationService(
            _context,
            OptionsFactory.Create(options),
            _userService,
            NullLogger<TelegramVerificationService>.Instance,
            _access);
    }

    private async Task<UserAccount> SeedUserAsync(
        string username,
        long? telegramId = null,
        long regDate = 1_700_000_000,
        long? lastLogin = null,
        bool verified = true,
        string role = "user",
        long playTime = 0)
    {
        var user = new UserAccount
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Username = username,
            RealName = username.ToUpperInvariant(),
            HashPassword = "x",
            RegDate = regDate,
            LastLogin = lastLogin,
            Role = role,
            TelegramId = telegramId,
            TelegramUsername = telegramId.HasValue ? "tg_" + username : null,
            TelegramLinkedAt = telegramId.HasValue ? 1_700_000_500 : null,
            IsTelegramVerified = verified,
            Stats = new UserData { PlayTime = playTime, Murders = 2, Deaths = 3 }
        };
        _context.McAuthAccounts.Add(user);
        await _context.SaveChangesAsync();
        return user;
    }

    [Fact]
    public async Task Profile_ReturnsExtendedFieldsAndBanCount()
    {
        var user = await SeedUserAsync("steve", telegramId: 9001, lastLogin: 1_700_000_100, playTime: 3600);
        _context.UserBans.AddRange(
            new UserBans { UserId = user.Id, Reason = "old", IsActive = false, CreatedAt = 100 },
            new UserBans
            {
                UserId = user.Id, Reason = "cheating", IsActive = true, CreatedAt = 200,
                ExpiresAt = DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeSeconds()
            });
        await _context.SaveChangesAsync();
        _access.Snapshots[user.Id] = new UserAccessSnapshot(true, "user", 0, BanStatus.NotBanned);

        var profile = await _telegram.GetUserByTelegramIdAsync(9001);

        Assert.NotNull(profile);
        Assert.Equal(1_700_000_000, profile!.RegisteredAt);
        Assert.Equal(1_700_000_100, profile.LastLoginAt);
        Assert.Equal(2, profile.TotalBansCount);
        Assert.True(profile.VerificationRequired);
        Assert.True(profile.IsBanned);
        Assert.Equal("cheating", profile.BanReason);
        Assert.NotNull(profile.BanExpiresAt);
        Assert.Equal(2, profile.Statistics.Murders);

        var missingTimes = await SeedUserAsync("newbie", telegramId: 9002, regDate: 0, lastLogin: null);
        var second = await _telegram.GetUserByTelegramIdAsync(9002);
        Assert.NotNull(second);
        Assert.Null(second!.RegisteredAt);
        Assert.Null(second.LastLoginAt);
        Assert.Equal(0, second.TotalBansCount);
        Assert.Null(await _telegram.GetUserByTelegramIdAsync(9999));
    }

    [Fact]
    public async Task Servers_ReturnsOnlyActiveServersAndHidesInternalFields()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var online = new ServerManifest
        {
            ServerName = "Main <b>", AppVersion = "1.21.1", LoaderType = "neoforge",
            IpAddress = "10.0.0.1", IsActive = true, MetricsUrl = "http://internal:9999/metrics"
        };
        var offline = new ServerManifest
        {
            ServerName = "Test", AppVersion = "1.21.1", LoaderType = "fabric",
            IpAddress = "10.0.0.2", IsActive = true
        };
        var uncheckedServer = new ServerManifest
        {
            ServerName = "Fresh", AppVersion = "1.20.1", LoaderType = "forge",
            IpAddress = "10.0.0.3", IsActive = true
        };
        var inactive = new ServerManifest
        {
            ServerName = "Hidden", AppVersion = "1.0", LoaderType = "vanilla",
            IpAddress = "10.0.0.4", IsActive = false
        };
        _context.ServerManifests.AddRange(online, offline, uncheckedServer, inactive);
        await _context.SaveChangesAsync();

        _context.ServerStatuses.AddRange(
            new ServerStatus
            {
                ServerId = online.Id, IsOnline = true, PlayersOnline = 14, PlayersMax = 50,
                LatencyMs = 38, UptimeSeconds = null, OnlineSince = now - 120,
                LastCheckedAt = now - 5, LastError = "secret-last-error",
                MetricsError = "secret-metrics-error"
            },
            new ServerStatus
            {
                ServerId = offline.Id, IsOnline = false, PlayersOnline = 99, PlayersMax = 999,
                LatencyMs = 500, UptimeSeconds = 1000, LastCheckedAt = 1_700_000_000,
                LastError = "connection refused", MetricsError = "metrics failed"
            });
        await _context.SaveChangesAsync();

        var controller = new InternalTelegramController(
            _telegram, null!, _context, _access, NullLogger<InternalTelegramController>.Instance);
        var result = await controller.GetServers(CancellationToken.None);
        var response = Assert.IsType<TelegramServersResponseDto>(
            Assert.IsType<OkObjectResult>(result).Value);

        Assert.Equal(new[] { online.Id, offline.Id, uncheckedServer.Id },
            response.Servers.Select(s => s.ServerId));
        var onlineDto = response.Servers[0];
        Assert.True(onlineDto.IsOnline);
        Assert.Equal(14, onlineDto.PlayersOnline);
        Assert.Equal(50, onlineDto.PlayersMax);
        Assert.Equal(38, onlineDto.LatencyMs);
        Assert.InRange(onlineDto.UptimeSeconds!.Value, 118, 125);
        Assert.Equal(now - 5, onlineDto.LastCheckedAt);
        Assert.Equal("Main <b>", onlineDto.ServerName);
        Assert.Equal("1.21.1", onlineDto.GameVersion);
        Assert.Equal("neoforge", onlineDto.LoaderType);

        var offlineDto = response.Servers[1];
        Assert.False(offlineDto.IsOnline);
        Assert.Null(offlineDto.PlayersOnline);
        Assert.Null(offlineDto.PlayersMax);
        Assert.Null(offlineDto.LatencyMs);
        Assert.Null(offlineDto.UptimeSeconds);
        Assert.Equal(1_700_000_000, offlineDto.LastCheckedAt);

        var uncheckedDto = response.Servers[2];
        Assert.False(uncheckedDto.IsOnline);
        Assert.Null(uncheckedDto.PlayersOnline);
        Assert.Null(uncheckedDto.PlayersMax);
        Assert.Null(uncheckedDto.LatencyMs);
        Assert.Null(uncheckedDto.UptimeSeconds);
        Assert.Null(uncheckedDto.LastCheckedAt);

        var json = JsonSerializer.Serialize(response);
        foreach (var forbidden in new[]
                 {
                     "lastError", "metricsError", "metricsUrl", "ipAddress", "address",
                     "secret-last-error", "secret-metrics-error", "internal:9999", "Hidden"
                 })
        {
            Assert.DoesNotContain(forbidden, json, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Unlink_SuccessVerificationRequiredAndConsumesChallenges()
    {
        var user = await SeedUserAsync("steve", telegramId: 9101, lastLogin: 1_700_000_200);
        var pending = new TelegramVerification
        {
            ChallengeId = Guid.NewGuid(), UserId = user.Id, Purpose = TelegramPurposes.Link,
            LinkTokenHash = new string('a', 64), ExpiresAt = DateTime.UtcNow.AddMinutes(10),
            CreatedAt = DateTime.UtcNow
        };
        _context.TelegramVerifications.Add(pending);
        await _context.SaveChangesAsync();
        _access.Snapshots[user.Id] = new UserAccessSnapshot(true, "user", 0, BanStatus.NotBanned);

        var result = await CreateService(verificationRequired: true).UnlinkAsync(9101);

        Assert.True(result.Success);
        Assert.Equal("steve", result.Username);
        Assert.Equal("STEVE", result.RealName);
        Assert.True(result.VerificationRequired);
        var stored = await _context.McAuthAccounts.AsNoTracking().SingleAsync(u => u.Id == user.Id);
        Assert.Null(stored.TelegramId);
        Assert.Null(stored.TelegramUsername);
        Assert.Null(stored.TelegramLinkedAt);
        Assert.False(stored.IsTelegramVerified);
        Assert.NotNull((await _context.TelegramVerifications.AsNoTracking().SingleAsync(v => v.Id == pending.Id)).ConsumedAt);

        var controller = new InternalTelegramController(
            CreateService(verificationRequired: false), null!, _context, _access,
            NullLogger<InternalTelegramController>.Instance);
        var missing = await controller.UnlinkUser(9101, CancellationToken.None);
        var missingResult = Assert.IsType<ObjectResult>(missing);
        Assert.Equal(404, missingResult.StatusCode);
        var payload = JsonSerializer.SerializeToElement(
            missingResult.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal("USER_NOT_FOUND", payload.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Unlink_VerificationNotRequiredKeepsVerifiedFlagButClearsFields()
    {
        var user = await SeedUserAsync("alex", telegramId: 9102, verified: true);
        _access.Snapshots[user.Id] = new UserAccessSnapshot(true, "user", 0, BanStatus.NotBanned);

        var result = await CreateService(verificationRequired: true).UnlinkAsync(9102);
        Assert.True(result.Success);

        var second = await SeedUserAsync("maria", telegramId: 9103, verified: true);
        _access.Snapshots[second.Id] = new UserAccessSnapshot(true, "user", 0, BanStatus.NotBanned);
        var secondResult = await CreateService(verificationRequired: false).UnlinkAsync(9103);
        Assert.True(secondResult.Success);
        Assert.False(secondResult.VerificationRequired);
        var stored = await _context.McAuthAccounts.AsNoTracking().SingleAsync(u => u.Id == second.Id);
        Assert.Null(stored.TelegramId);
        Assert.True(stored.IsTelegramVerified);
    }

    [Fact]
    public async Task Unlink_RejectsBannedAndDisabledAndUnknown()
    {
        var user = await SeedUserAsync("banned", telegramId: 9104);
        _access.Snapshots[user.Id] = new UserAccessSnapshot(
            true, "user", 0, new BanStatus(true, "cheating", null, "root"));

        var banned = await _telegram.UnlinkAsync(9104);
        Assert.False(banned.Success);
        Assert.Equal("ACCOUNT_BANNED", banned.Error);
        Assert.NotNull((await _context.McAuthAccounts.AsNoTracking().SingleAsync(u => u.Id == user.Id)).TelegramId);

        var notFound = await _telegram.UnlinkAsync(999999);
        Assert.False(notFound.Success);
        Assert.Equal("USER_NOT_FOUND", notFound.Error);

        var disabled = await CreateService(verificationRequired: true, enabled: false).UnlinkAsync(9104);
        Assert.False(disabled.Success);
        Assert.Equal("TELEGRAM_BOT_DISABLED", disabled.Error);
    }

    [Fact]
    public async Task Cleanup_KeepsAccountsWithLoginHistoryAfterUnlink()
    {
        var now = DateTime.UtcNow;
        var old = new DateTimeOffset(now.AddHours(-48)).ToUnixTimeSeconds();

        var playerAfterUnlink = await SeedUserAsync(
            "played", telegramId: null, regDate: old, lastLogin: old + 10, verified: false);
        var abandoned = await SeedUserAsync(
            "abandoned", telegramId: null, regDate: old, lastLogin: null, verified: false);
        var abandonedZero = await SeedUserAsync(
            "abandoned_zero", telegramId: null, regDate: old, lastLogin: 0, verified: false);

        var result = await TelegramVerificationCleanupService.CleanupAsync(
            _context,
            verificationRequired: true,
            unverifiedAccountRetentionHours: 24,
            nowUtc: now);

        Assert.Equal(2, result.Accounts);
        _context.ChangeTracker.Clear();
        Assert.NotNull(await _context.McAuthAccounts.FindAsync(playerAfterUnlink.Id));
        Assert.Null(await _context.McAuthAccounts.FindAsync(abandoned.Id));
        Assert.Null(await _context.McAuthAccounts.FindAsync(abandonedZero.Id));
    }

    private sealed class ConfigurableAccessService : IUserAccessService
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

    private sealed class FakeJwtService : IJwtService
    {
        public string GenerateToken(UserAccount user) => "jwt";

        public ClaimsPrincipal ValidateToken(string token) => new(new ClaimsIdentity());
    }
}
