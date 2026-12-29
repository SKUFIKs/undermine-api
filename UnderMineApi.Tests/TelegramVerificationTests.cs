using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OptionsFactory = Microsoft.Extensions.Options.Options;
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
using UnderMineApi.Services.Telegram;
using Xunit;

namespace UnderMineApi.Tests;

public class TelegramVerificationTests : IDisposable
{
    private const string BotUsername = "UnderMineBot";
    private const string InternalToken = "01234567890123456789012345678901";

    private readonly SqliteConnection _connection;
    private readonly AppDbContext _context;
    private readonly TelegramBotOptions _options;
    private readonly FakeAccessService _access = new();
    private readonly FakeJwtService _jwt = new();
    private readonly UserService _userService;
    private readonly TelegramVerificationService _telegram;
    private readonly AuthController _auth;

    public TelegramVerificationTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        var dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .Options;

        _context = new AppDbContext(dbOptions);
        _context.Database.EnsureCreated();

        _options = new TelegramBotOptions
        {
            Enabled = true,
            VerificationRequired = true,
            Username = BotUsername,
            InternalToken = InternalToken,
            ChallengeTtlMinutes = 15,
            CodeTtlMinutes = 10,
            MaxCodeAttempts = 5,
            ResendCooldownSeconds = 60,
            UnverifiedAccountRetentionHours = 24
        };

        _userService = new UserService(
            _context,
            new BcryptPasswordHasher(),
            NullLogger<UserService>.Instance,
            new AdminAuditService(
                _context,
                NullLogger<AdminAuditService>.Instance,
                new HttpContextAccessor()),
            _access,
            _jwt);

        _telegram = new TelegramVerificationService(
            _context,
            OptionsFactory.Create(_options),
            _userService,
            NullLogger<TelegramVerificationService>.Instance,
            _access);

        _auth = new AuthController(
            _context,
            NullLogger<AuthController>.Instance,
            _jwt,
            _access,
            _userService,
            OptionsFactory.Create(new RegistrationOptions()),
            new BcryptPasswordHasher(),
            _telegram,
            OptionsFactory.Create(_options));

        _auth.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext()
        };
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task Register_IssueCode_Confirm_ReturnsJwtAndLinksTelegram()
    {
        var registerResult = await _auth.Register(new RegRequestDto
        {
            Login = "player",
            Password = "secret123",
            DeviceId = "device-0123456789abcdef"
        }, CancellationToken.None);

        var registered = Assert.IsType<AuthResponseDto>(
            Assert.IsType<OkObjectResult>(registerResult).Value);

        Assert.True(registered.RequiresVerification);
        Assert.NotNull(registered.ChallengeId);
        Assert.NotNull(registered.BotLink);
        Assert.StartsWith($"https://t.me/{BotUsername}?start=link_", registered.BotLink);

        var linkToken = ExtractStartPayload(registered.BotLink!);
        var issued = await _telegram.IssueCodeAsync(linkToken, 123456789, "skuf");

        Assert.True(issued.Success, issued.Error);
        Assert.Matches("^[0-9]{6}$", issued.Code);
        Assert.Equal("player", issued.Username);
        Assert.Equal(TelegramPurposes.Register, issued.Purpose);

        var confirmResult = await _auth.ConfirmTelegram(new TelegramConfirmRequestDto
        {
            ChallengeId = registered.ChallengeId!.Value,
            Code = issued.Code!
        }, CancellationToken.None);

        var confirmOk = Assert.IsType<OkObjectResult>(confirmResult);
        var payload = JsonSerializer.SerializeToElement(confirmOk.Value);
        Assert.True(payload.GetProperty("success").GetBoolean());
        Assert.Equal("player", payload.GetProperty("login").GetString());
        Assert.Equal("jwt", payload.GetProperty("token").GetString());

        _context.ChangeTracker.Clear();
        var stored = await _context.McAuthAccounts
            .Include(u => u.Stats)
            .SingleAsync(u => u.Username == "player");

        Assert.Equal(123456789, stored.TelegramId);
        Assert.Equal("skuf", stored.TelegramUsername);
        Assert.True(stored.IsTelegramVerified);
        Assert.NotNull(stored.TelegramLinkedAt);

        var verification = await _context.TelegramVerifications
            .SingleAsync(v => v.ChallengeId == registered.ChallengeId.Value);
        Assert.NotNull(verification.ConsumedAt);
    }

    [Fact]
    public async Task Register_WithoutVerification_SetsAccountVerified()
    {
        _options.VerificationRequired = false;

        var registerResult = await _auth.Register(new RegRequestDto
        {
            Login = "legacy",
            Password = "secret123",
            DeviceId = "device-0123456789abcdef"
        }, CancellationToken.None);

        var registered = Assert.IsType<AuthResponseDto>(
            Assert.IsType<OkObjectResult>(registerResult).Value);

        Assert.False(registered.RequiresVerification);
        Assert.Null(registered.ChallengeId);

        _context.ChangeTracker.Clear();
        var stored = await _context.McAuthAccounts.SingleAsync(u => u.Username == "legacy");
        Assert.True(stored.IsTelegramVerified);
    }

    [Fact]
    public async Task Register_RetryAfterFailedVerification_ResumesWithFreshChallenge()
    {
        var first = await _auth.Register(new RegRequestDto
        {
            Login = "player",
            Password = "secret123",
            DeviceId = "device-0123456789abcdef"
        }, CancellationToken.None);

        var firstPayload = Assert.IsType<AuthResponseDto>(
            Assert.IsType<OkObjectResult>(first).Value);

        var second = await _auth.Register(new RegRequestDto
        {
            Login = "player",
            Password = "secret123",
            DeviceId = "device-0123456789abcdef"
        }, CancellationToken.None);

        var secondPayload = Assert.IsType<AuthResponseDto>(
            Assert.IsType<OkObjectResult>(second).Value);

        Assert.True(secondPayload.RequiresVerification);
        Assert.NotNull(secondPayload.ChallengeId);
        Assert.NotNull(secondPayload.BotLink);
        Assert.NotEqual(firstPayload.ChallengeId, secondPayload.ChallengeId);
        Assert.NotEqual(firstPayload.BotLink, secondPayload.BotLink);
        Assert.Equal(1, await _context.McAuthAccounts.CountAsync(u => u.Username == "player"));

        var previousChallenge = await _context.TelegramVerifications
            .SingleAsync(v => v.ChallengeId == firstPayload.ChallengeId!.Value);
        Assert.NotNull(previousChallenge.ConsumedAt);
    }

    [Fact]
    public async Task Register_UnverifiedAccountsDoNotConsumeDeviceLimit()
    {
        var hasher = new BcryptPasswordHasher();
        var passwordHash = hasher.HashPassword("secret123");
        await SeedUserAsync("abandoned1", verified: false, deviceId: "device-0123456789abcdef", hash: passwordHash);
        await SeedUserAsync("abandoned2", verified: false, deviceId: "device-0123456789abcdef", hash: passwordHash);

        var registerResult = await _auth.Register(new RegRequestDto
        {
            Login = "freshplayer",
            Password = "secret123",
            DeviceId = "device-0123456789abcdef"
        }, CancellationToken.None);

        var registered = Assert.IsType<AuthResponseDto>(
            Assert.IsType<OkObjectResult>(registerResult).Value);
        Assert.True(registered.RequiresVerification);
        Assert.NotNull(registered.ChallengeId);
    }

    [Fact]
    public async Task Register_UnverifiedAccountsDoNotConsumeIpLimit()
    {
        var hasher = new BcryptPasswordHasher();
        var passwordHash = hasher.HashPassword("secret123");
        for (var i = 0; i < 4; i++)
        {
            await SeedUserAsync($"ipabandoned{i}", verified: false,
                deviceId: $"device-ip-test-{i:00000000}", hash: passwordHash, regIp: "198.51.100.7");
        }
        _auth.ControllerContext.HttpContext!.Connection.RemoteIpAddress =
            System.Net.IPAddress.Parse("198.51.100.7");

        var registerResult = await _auth.Register(new RegRequestDto
        {
            Login = "freshipuser",
            Password = "secret123",
            DeviceId = "device-0123456789abcdef"
        }, CancellationToken.None);

        var registered = Assert.IsType<AuthResponseDto>(
            Assert.IsType<OkObjectResult>(registerResult).Value);
        Assert.True(registered.RequiresVerification);
        Assert.NotNull(registered.ChallengeId);
    }

    [Fact]
    public async Task Register_VerifiedAccountsStillEnforceDeviceLimit()
    {
        await SeedUserAsync("verified1", verified: true, telegramId: 501,
            deviceId: "device-0123456789abcdef");
        await SeedUserAsync("verified2", verified: true, telegramId: 502,
            deviceId: "device-0123456789abcdef");

        var registerResult = await _auth.Register(new RegRequestDto
        {
            Login = "thirdplayer",
            Password = "secret123",
            DeviceId = "device-0123456789abcdef"
        }, CancellationToken.None);

        var limited = Assert.IsType<ObjectResult>(registerResult);
        Assert.Equal(StatusCodes.Status429TooManyRequests, limited.StatusCode);
        var payload = JsonSerializer.SerializeToElement(limited.Value);
        Assert.Equal("DEVICE_LIMIT", payload.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Register_RetryWithWrongPassword_IsStillRejected()
    {
        var first = await _auth.Register(new RegRequestDto
        {
            Login = "player",
            Password = "secret123",
            DeviceId = "device-0123456789abcdef"
        }, CancellationToken.None);
        Assert.IsType<OkObjectResult>(first);

        var second = await _auth.Register(new RegRequestDto
        {
            Login = "player",
            Password = "different123",
            DeviceId = "device-0123456789abcdef"
        }, CancellationToken.None);

        var conflict = Assert.IsType<ConflictObjectResult>(second);
        Assert.Equal(StatusCodes.Status409Conflict, conflict.StatusCode);
    }

    [Fact]
    public async Task Login_UnverifiedAccount_ReturnsChallengeInsteadOfJwt()
    {
        var hasher = new BcryptPasswordHasher();
        await SeedUserAsync("player", hash: hasher.HashPassword("secret123"));

        var loginResult = await _auth.Login(new LogRequestDto
        {
            Login = "player",
            Password = "secret123"
        });

        var forbidden = Assert.IsType<ObjectResult>(loginResult);
        Assert.Equal(StatusCodes.Status403Forbidden, forbidden.StatusCode);

        var payload = JsonSerializer.SerializeToElement(forbidden.Value);
        Assert.Equal("TELEGRAM_NOT_VERIFIED", payload.GetProperty("error").GetString());
        Assert.True(payload.TryGetProperty("challengeId", out var challengeId));
        Assert.NotEqual(Guid.Empty, challengeId.GetGuid());
        Assert.StartsWith($"https://t.me/{BotUsername}?start=link_",
            payload.GetProperty("botLink").GetString());
    }

    [Fact]
    public async Task IssueCode_AcceptsRawTokenWithoutLinkPrefix()
    {
        var player = await SeedUserAsync("player");
        var challenge = await _telegram.CreateChallengeAsync(
            player, TelegramPurposes.Register, "127.0.0.1");

        var payload = ExtractStartPayload(challenge.BotLink);
        var rawToken = payload.StartsWith(TelegramVerificationTokens.LinkPrefix, StringComparison.Ordinal)
            ? payload[TelegramVerificationTokens.LinkPrefix.Length..]
            : payload;

        var issued = await _telegram.IssueCodeAsync(rawToken, 123, "player");

        Assert.True(issued.Success, issued.Error);
    }

    [Fact]
    public async Task IssueCode_RejectsTelegramIdLinkedToAnotherAccount()
    {
        var other = await SeedUserAsync("other", verified: true, telegramId: 777);
        var player = await SeedUserAsync("player");

        var challenge = await _telegram.CreateChallengeAsync(
            player, TelegramPurposes.Register, "127.0.0.1");

        var issued = await _telegram.IssueCodeAsync(
            ExtractStartPayload(challenge.BotLink), 777, "other");

        Assert.False(issued.Success);
        Assert.Equal("TELEGRAM_ALREADY_LINKED", issued.Error);
        Assert.Equal(777, other.TelegramId);
    }

    [Fact]
    public async Task Confirm_InvalidCode_CountsAttemptsAndLocksAfterMaximum()
    {
        var player = await SeedUserAsync("player");
        var challenge = await _telegram.CreateChallengeAsync(
            player, TelegramPurposes.Register, "127.0.0.1");
        var issued = await _telegram.IssueCodeAsync(
            ExtractStartPayload(challenge.BotLink), 123, "player");
        Assert.True(issued.Success, issued.Error);

        for (var attempt = 1; attempt < _options.MaxCodeAttempts; attempt++)
        {
            var result = await _telegram.ConfirmAsync(
                challenge.ChallengeId, "000000", "127.0.0.1");

            Assert.False(result.Success);
            Assert.Equal("INVALID_CODE", result.Error);
            Assert.Equal(_options.MaxCodeAttempts - attempt, result.RemainingAttempts);
        }

        var locked = await _telegram.ConfirmAsync(
            challenge.ChallengeId, "000000", "127.0.0.1");

        Assert.False(locked.Success);
        Assert.Equal("TOO_MANY_ATTEMPTS", locked.Error);
        Assert.Equal(0, locked.RemainingAttempts);
    }

    [Fact]
    public async Task IssueCode_RejectsExpiredChallenge()
    {
        var player = await SeedUserAsync("player");
        var challenge = await _telegram.CreateChallengeAsync(
            player, TelegramPurposes.Register, "127.0.0.1");

        var row = await _context.TelegramVerifications
            .SingleAsync(v => v.ChallengeId == challenge.ChallengeId);
        row.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
        await _context.SaveChangesAsync();

        var issued = await _telegram.IssueCodeAsync(
            ExtractStartPayload(challenge.BotLink), 123, "player");

        Assert.False(issued.Success);
        Assert.Equal("CHALLENGE_EXPIRED", issued.Error);
    }

    [Fact]
    public async Task Confirm_RejectsExpiredCode()
    {
        var player = await SeedUserAsync("player");
        var challenge = await _telegram.CreateChallengeAsync(
            player, TelegramPurposes.Register, "127.0.0.1");
        var issued = await _telegram.IssueCodeAsync(
            ExtractStartPayload(challenge.BotLink), 123, "player");
        Assert.True(issued.Success, issued.Error);

        var row = await _context.TelegramVerifications
            .SingleAsync(v => v.ChallengeId == challenge.ChallengeId);
        row.CodeExpiresAt = DateTime.UtcNow.AddMinutes(-1);
        await _context.SaveChangesAsync();

        var result = await _telegram.ConfirmAsync(
            challenge.ChallengeId, issued.Code!, "127.0.0.1");

        Assert.False(result.Success);
        Assert.Equal("CODE_EXPIRED", result.Error);
    }

    [Fact]
    public async Task Confirm_RejectsChallengeReuse()
    {
        var player = await SeedUserAsync("player");
        var challenge = await _telegram.CreateChallengeAsync(
            player, TelegramPurposes.Register, "127.0.0.1");
        var issued = await _telegram.IssueCodeAsync(
            ExtractStartPayload(challenge.BotLink), 123, "player");
        Assert.True(issued.Success, issued.Error);

        var first = await _telegram.ConfirmAsync(
            challenge.ChallengeId, issued.Code!, "127.0.0.1");
        Assert.True(first.Success, first.Error);

        var second = await _telegram.ConfirmAsync(
            challenge.ChallengeId, issued.Code!, "127.0.0.1");

        Assert.False(second.Success);
        Assert.Equal("CHALLENGE_ALREADY_USED", second.Error);
    }

    [Fact]
    public async Task Resend_EnforcesCooldownAndInvalidatesOldLink()
    {
        var player = await SeedUserAsync("player");
        var challenge = await _telegram.CreateChallengeAsync(
            player, TelegramPurposes.Register, "127.0.0.1");

        var tooSoon = await _telegram.ResendAsync(challenge.ChallengeId, "127.0.0.1");
        Assert.False(tooSoon.Success);
        Assert.Equal("RESEND_COOLDOWN", tooSoon.Error);
        Assert.True(tooSoon.RetryAfterSeconds > 0);

        var row = await _context.TelegramVerifications
            .SingleAsync(v => v.ChallengeId == challenge.ChallengeId);
        row.CreatedAt = DateTime.UtcNow.AddMinutes(-2);
        await _context.SaveChangesAsync();

        var resent = await _telegram.ResendAsync(challenge.ChallengeId, "127.0.0.1");
        Assert.True(resent.Success, resent.Error);
        Assert.NotNull(resent.Challenge);

        var oldIssued = await _telegram.IssueCodeAsync(
            ExtractStartPayload(challenge.BotLink), 123, "player");
        Assert.False(oldIssued.Success);
        Assert.Equal("CHALLENGE_ALREADY_USED", oldIssued.Error);

        var newIssued = await _telegram.IssueCodeAsync(
            ExtractStartPayload(resent.Challenge!.BotLink), 123, "player");
        Assert.True(newIssued.Success, newIssued.Error);
    }

    [Fact]
    public async Task StartLink_CreatesChallengeAndRejectsLinkedAccount()
    {
        var player = await SeedUserAsync("player");

        var started = await _telegram.StartLinkAsync(player.Id, "127.0.0.1");
        Assert.True(started.Success, started.Error);
        Assert.NotNull(started.Challenge);
        Assert.Equal(TelegramPurposes.Link, started.Challenge!.Purpose);

        var alreadyLinked = await SeedUserAsync(
            "linked", verified: true, telegramId: 555);

        var rejected = await _telegram.StartLinkAsync(alreadyLinked.Id, "127.0.0.1");
        Assert.False(rejected.Success);
        Assert.Equal("ACCOUNT_ALREADY_LINKED", rejected.Error);
    }

    [Fact]
    public async Task LinkStartEndpoint_ReturnsChallengeForAuthenticatedUser()
    {
        var player = await SeedUserAsync("player");
        var controller = CreateUserController(player);

        var result = await controller.StartTelegramLink(CancellationToken.None);

        var response = Assert.IsType<TelegramChallengeResponseDto>(
            Assert.IsType<OkObjectResult>(result).Value);

        Assert.NotEqual(Guid.Empty, response.ChallengeId);
        Assert.StartsWith($"https://t.me/{BotUsername}?start=link_", response.BotLink);
    }

    [Fact]
    public async Task UserData_ExposesTelegramLinkedFlag()
    {
        var player = await SeedUserAsync("player", verified: true, telegramId: 123);
        var controller = CreateUserController(player);

        var result = await controller.GetUserData();

        var payload = JsonSerializer.SerializeToElement(
            Assert.IsType<OkObjectResult>(result).Value,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.True(payload.GetProperty("telegramLinked").GetBoolean());
        Assert.Equal("player", payload.GetProperty("username").GetString());
    }

    [Fact]
    public async Task GetUserByTelegramId_ReturnsProfileAndBanState()
    {
        var user = await SeedUserAsync(
            "player",
            verified: true,
            telegramId: 999,
            stats: new UserData { PlayTime = 3600, Murders = 2, Deaths = 3 });

        _context.UserBans.Add(new UserBans
        {
            UserId = user.Id,
            Reason = "cheating",
            BannedBy = "root",
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            IsActive = true
        });
        await _context.SaveChangesAsync();

        var profile = await _telegram.GetUserByTelegramIdAsync(999);

        Assert.NotNull(profile);
        Assert.Equal(user.Id, profile!.UserId);
        Assert.Equal("player", profile.Username);
        Assert.True(profile.IsBanned);
        Assert.Equal("cheating", profile.BanReason);
        Assert.Equal(3600, profile.Statistics.PlayTime);
        Assert.Equal(2, profile.Statistics.Murders);
        Assert.Equal(3, profile.Statistics.Deaths);
        Assert.False(profile.Statistics.HasServerStats);
        Assert.NotNull(profile.TelegramLinkedAt);

        Assert.Null(await _telegram.GetUserByTelegramIdAsync(123456));
    }

    [Fact]
    public async Task GetUserByTelegramId_ReturnsAggregatedServerStatistics()
    {
        var user = await SeedUserAsync(
            "player",
            verified: true,
            telegramId: 999,
            stats: new UserData { PlayTime = 10, Murders = 1, Deaths = 1 });
        var server = new ServerManifest
        {
            ServerName = "main",
            AppVersion = "1.21.1",
            LoaderType = "neoforge",
            IpAddress = "127.0.0.1",
            IsActive = true
        };
        _context.ServerManifests.Add(server);
        await _context.SaveChangesAsync();

        var normalizedUuid = Guid.Parse(user.Uuid).ToString("D");
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        void AddStat(string statId, long total) =>
            _context.ServerPlayerStats.Add(new ServerPlayerStat
            {
                ServerId = server.Id,
                PlayerUuid = normalizedUuid,
                PlayerName = "Player",
                StatType = "minecraft:custom",
                StatId = statId,
                Total = total,
                UpdatedAt = now,
                ReceivedAt = now
            });

        AddStat("minecraft:play_time", 24_000);
        AddStat("minecraft:mob_kills", 10);
        AddStat("minecraft:player_kills", 2);
        AddStat("minecraft:deaths", 4);
        AddStat("minecraft:walk_one_cm", 12_345);
        AddStat("minecraft:damage_dealt", 750);
        AddStat("minecraft:damage_taken", 400);
        await _context.SaveChangesAsync();

        var telegram = new TelegramVerificationService(
            _context,
            OptionsFactory.Create(_options),
            _userService,
            NullLogger<TelegramVerificationService>.Instance,
            _access,
            playerStats: new PlayerStatsService(
                _context,
                OptionsFactory.Create(new PlayerStatsOptions()),
                NullLogger<PlayerStatsService>.Instance));

        var profile = await telegram.GetUserByTelegramIdAsync(999);

        Assert.NotNull(profile);
        Assert.True(profile!.Statistics.HasServerStats);
        Assert.Equal(1_200, profile.Statistics.PlayTime);
        Assert.Equal(1_200, profile.Statistics.PlayTimeSeconds);
        Assert.Equal(12, profile.Statistics.Murders);
        Assert.Equal(4, profile.Statistics.Deaths);
        Assert.Equal(123, profile.Statistics.DistanceMeters);
        Assert.Equal(10, profile.Statistics.MobKills);
        Assert.Equal(2, profile.Statistics.PlayerKills);
        Assert.Equal(750, profile.Statistics.DamageDealt);
        Assert.Equal(400, profile.Statistics.DamageTaken);
    }

    [Fact]
    public async Task InternalController_ReturnsProfileAndNotFound()
    {
        var user = await SeedUserAsync(
            "player",
            verified: true,
            telegramId: 999,
            stats: new UserData { PlayTime = 10, Murders = 1, Deaths = 2 });

        var controller = new InternalTelegramController(
            _telegram,
            null!,
            _context,
            _access,
            NullLogger<InternalTelegramController>.Instance);

        var found = await controller.GetUserByTelegramId(999, CancellationToken.None);
        var profile = Assert.IsType<TelegramUserProfileDto>(
            Assert.IsType<OkObjectResult>(found).Value);

        Assert.Equal(user.Id, profile.UserId);
        Assert.Equal(10, profile.Statistics.PlayTime);

        var missing = await controller.GetUserByTelegramId(123456, CancellationToken.None);
        Assert.IsType<NotFoundObjectResult>(missing);
    }

    [Fact]
    public async Task Cleanup_RemovesOldChallengesAndAbandonedUnverifiedAccounts()
    {
        var now = DateTime.UtcNow;

        var verified = await SeedUserAsync(
            "verified",
            verified: true,
            regDate: new DateTimeOffset(now.AddDays(-10)).ToUnixTimeSeconds());

        _context.TelegramVerifications.AddRange(
            new TelegramVerification
            {
                ChallengeId = Guid.NewGuid(),
                UserId = verified.Id,
                Purpose = TelegramPurposes.Link,
                LinkTokenHash = new string('a', 64),
                ExpiresAt = now.AddHours(-25),
                CreatedAt = now.AddHours(-26)
            },
            new TelegramVerification
            {
                ChallengeId = Guid.NewGuid(),
                UserId = verified.Id,
                Purpose = TelegramPurposes.Link,
                LinkTokenHash = new string('b', 64),
                ExpiresAt = now.AddHours(1),
                CreatedAt = now
            });

        var abandoned = await SeedUserAsync(
            "abandoned",
            regDate: new DateTimeOffset(now.AddHours(-25)).ToUnixTimeSeconds());
        var fresh = await SeedUserAsync(
            "fresh",
            regDate: new DateTimeOffset(now.AddHours(-1)).ToUnixTimeSeconds());
        var admin = await SeedUserAsync(
            "admin",
            role: "admin",
            regDate: new DateTimeOffset(now.AddDays(-10)).ToUnixTimeSeconds());

        await _context.SaveChangesAsync();

        var result = await TelegramVerificationCleanupService.CleanupAsync(
            _context,
            verificationRequired: true,
            unverifiedAccountRetentionHours: 24,
            nowUtc: now);

        Assert.Equal(1, result.Challenges);
        Assert.Equal(1, result.Accounts);

        _context.ChangeTracker.Clear();
        Assert.Equal(1, await _context.TelegramVerifications.CountAsync());
        Assert.Null(await _context.McAuthAccounts.FindAsync(abandoned.Id));
        Assert.NotNull(await _context.McAuthAccounts.FindAsync(fresh.Id));
        Assert.NotNull(await _context.McAuthAccounts.FindAsync(verified.Id));
        Assert.NotNull(await _context.McAuthAccounts.FindAsync(admin.Id));
    }

    [Fact]
    public async Task Cleanup_DoesNotDeleteAccountsWhenVerificationIsNotRequired()
    {
        var now = DateTime.UtcNow;
        var user = await SeedUserAsync(
            "old-unverified",
            regDate: new DateTimeOffset(now.AddDays(-30)).ToUnixTimeSeconds());

        var result = await TelegramVerificationCleanupService.CleanupAsync(
            _context,
            verificationRequired: false,
            unverifiedAccountRetentionHours: 24,
            nowUtc: now);

        Assert.Equal(0, result.Accounts);
        Assert.NotNull(await _context.McAuthAccounts.FindAsync(user.Id));
    }

    private UserController CreateUserController(UserAccount user)
    {
        var identity = new ClaimsIdentity(new[]
        {
            new Claim("UserId", user.Id.ToString()),
            new Claim(ClaimTypes.Name, user.Username)
        }, authenticationType: "test");

        var controller = new UserController(
            _context,
            NullLogger<UserController>.Instance,
            _userService,
            _telegram,
            new PlayerStatsService(
                _context,
                OptionsFactory.Create(new PlayerStatsOptions()),
                NullLogger<PlayerStatsService>.Instance));

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(identity)
            }
        };

        return controller;
    }

    private async Task<UserAccount> SeedUserAsync(
        string username,
        bool verified = false,
        long? telegramId = null,
        string role = "user",
        string? hash = null,
        long? regDate = null,
        UserData? stats = null,
        string? deviceId = null,
        string? regIp = null)
    {
        var user = new UserAccount
        {
            Uuid = Guid.NewGuid().ToString("N"),
            Username = username,
            RealName = username,
            HashPassword = hash ?? "not-used-in-these-tests",
            DeviceId = deviceId,
            RegIp = regIp,
            RegIpPrefix = regIp,
            RegDate = regDate ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Role = role,
            IsTelegramVerified = verified,
            TelegramId = telegramId,
            TelegramUsername = telegramId.HasValue ? "linked" : null,
            TelegramLinkedAt = telegramId.HasValue
                ? DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                : null,
            Stats = stats ?? new UserData()
        };

        _context.McAuthAccounts.Add(user);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        return user;
    }

    private static string ExtractStartPayload(string botLink)
    {
        var query = new Uri(botLink).Query.TrimStart('?');
        var start = query
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .First(part => part.StartsWith("start=", StringComparison.Ordinal));

        return Uri.UnescapeDataString(start["start=".Length..]);
    }

    private sealed class FakeAccessService : IUserAccessService
    {
        public Task<UserAccessSnapshot> GetSnapshotAsync(long userId, CancellationToken ct = default) =>
            Task.FromResult(UserAccessSnapshot.Missing);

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

public class InternalBotAuthFilterTests
{
    private const string Token = "01234567890123456789012345678901";

    [Fact]
    public async Task DisabledBot_Returns503()
    {
        var context = await InvokeAsync(
            new TelegramBotOptions { Enabled = false },
            providedToken: Token);

        var result = Assert.IsType<ObjectResult>(context.Result);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, result.StatusCode);

        var payload = JsonSerializer.SerializeToElement(result.Value);
        Assert.Equal("TELEGRAM_BOT_DISABLED", payload.GetProperty("error").GetString());
    }

    [Fact]
    public async Task MissingOrWrongToken_Returns401()
    {
        var options = new TelegramBotOptions { Enabled = true, InternalToken = Token };

        var missingContext = await InvokeAsync(options, providedToken: null);
        var missingResult = Assert.IsType<ObjectResult>(missingContext.Result);
        Assert.Equal(StatusCodes.Status401Unauthorized, missingResult.StatusCode);

        var wrongContext = await InvokeAsync(
            options, providedToken: "wrong-token-that-is-long-enough-1234");
        var wrongResult = Assert.IsType<ObjectResult>(wrongContext.Result);
        Assert.Equal(StatusCodes.Status401Unauthorized, wrongResult.StatusCode);
    }

    [Fact]
    public async Task CorrectToken_AllowsAction()
    {
        var options = new TelegramBotOptions { Enabled = true, InternalToken = Token };

        var context = await InvokeAsync(options, providedToken: Token);

        Assert.Null(context.Result);
    }

    private static async Task<AuthorizationFilterContext> InvokeAsync(
        TelegramBotOptions options,
        string? providedToken)
    {
        var http = new DefaultHttpContext();
        http.Items["RequestId"] = "test-request";

        if (providedToken != null)
            http.Request.Headers[InternalBotAuthFilter.HeaderName] = providedToken;

        var actionContext = new ActionContext(
            http, new RouteData(), new ActionDescriptor());

        var context = new AuthorizationFilterContext(
            actionContext,
            Array.Empty<IFilterMetadata>());

        var filter = new InternalBotAuthFilter(
            OptionsFactory.Create(options),
            NullLogger<InternalBotAuthFilter>.Instance);

        await filter.OnAuthorizationAsync(context);

        return context;
    }
}
