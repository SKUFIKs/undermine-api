using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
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
using Xunit;

namespace UnderMineApi.Tests;

public class PlayerStatsServiceTests : IDisposable
{
    private const string Uuid = "11111111-1111-1111-1111-111111111111";
    private readonly SqliteConnection _connection;
    private readonly AppDbContext _context;
    private readonly PlayerStatsService _service;

    public PlayerStatsServiceTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .Options);
        _context.Database.EnsureCreated();
        _service = CreateService(_context, new PlayerStatsOptions());
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    private static PlayerStatsService CreateService(AppDbContext context, PlayerStatsOptions options) =>
        new(context, Microsoft.Extensions.Options.Options.Create(options), NullLogger<PlayerStatsService>.Instance);

    private async Task<ServerManifest> AddServerAsync(string name = "main")
    {
        var server = new ServerManifest
        {
            ServerName = name,
            AppVersion = "1.21.1",
            LoaderType = "neoforge",
            IpAddress = "127.0.0.1",
            IsActive = true
        };
        _context.ServerManifests.Add(server);
        await _context.SaveChangesAsync();
        return server;
    }

    private static PlayerStatsIngestDto Batch(long serverId, DateTimeOffset now, params PlayerStatEntryDto[] stats) => new()
    {
        ServerId = serverId,
        PlayerUuid = Uuid,
        PlayerName = "  Steve  ",
        ReportedAt = now.ToUnixTimeMilliseconds(),
        Stats = stats.ToList()
    };

    private static PlayerStatEntryDto Stat(
        string type, string id, long total, long updatedAt = 0) => new()
    {
        Type = type,
        Id = id,
        Total = total,
        UpdatedAt = updatedAt
    };

    [Fact]
    public async Task StoresBatchAndUpsertsExistingTotals()
    {
        var server = await AddServerAsync();
        var now = DateTimeOffset.UtcNow;
        var first = Batch(server.Id, now,
            Stat("minecraft:custom", "minecraft:play_time", 1200, now.ToUnixTimeMilliseconds()),
            Stat("minecraft:mined", "minecraft:stone", 15, now.ToUnixTimeMilliseconds()));

        var result = await _service.IngestAsync(first);

        Assert.Equal(PlayerStatsIngestStatus.Accepted, result.Status);
        var rows = await _context.ServerPlayerStats.AsNoTracking().OrderBy(s => s.StatId).ToListAsync();
        Assert.Equal(2, rows.Count);
        Assert.Equal("Steve", rows[0].PlayerName);
        Assert.Equal(Uuid, rows[0].PlayerUuid);
        Assert.Equal(server.Id, rows[0].ServerId);

        var later = now.AddSeconds(60);
        var second = Batch(server.Id, later,
            Stat("minecraft:custom", "minecraft:play_time", 2400, later.ToUnixTimeMilliseconds()));
        second.PlayerName = "Alex";

        result = await _service.IngestAsync(second);

        Assert.Equal(PlayerStatsIngestStatus.Accepted, result.Status);
        rows = await _context.ServerPlayerStats.AsNoTracking().OrderBy(s => s.StatId).ToListAsync();
        Assert.Equal(2, rows.Count);
        var playTime = rows.Single(r => r.StatId == "minecraft:play_time");
        Assert.Equal(2400, playTime.Total);
        Assert.Equal("Alex", playTime.PlayerName);
        Assert.Equal(15, rows.Single(r => r.StatId == "minecraft:stone").Total);
    }

    [Fact]
    public async Task OlderOutOfOrderReportDoesNotOverwriteNewerTotal()
    {
        var server = await AddServerAsync();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        Assert.Equal(PlayerStatsIngestStatus.Accepted, (await _service.IngestAsync(
            Batch(server.Id, DateTimeOffset.FromUnixTimeMilliseconds(now),
                Stat("minecraft:custom", "minecraft:deaths", 10, now)))).Status);

        // A delayed batch with an older updatedAt must be ignored.
        Assert.Equal(PlayerStatsIngestStatus.Accepted, (await _service.IngestAsync(
            Batch(server.Id, DateTimeOffset.FromUnixTimeMilliseconds(now),
                Stat("minecraft:custom", "minecraft:deaths", 4, now - 60_000)))).Status);

        var row = await _context.ServerPlayerStats.AsNoTracking().SingleAsync();
        Assert.Equal(10, row.Total);
        Assert.Equal(now, row.UpdatedAt);

        // A newer report overwrites, including a vanilla reset to zero.
        Assert.Equal(PlayerStatsIngestStatus.Accepted, (await _service.IngestAsync(
            Batch(server.Id, DateTimeOffset.FromUnixTimeMilliseconds(now + 1000),
                Stat("minecraft:custom", "minecraft:deaths", 0, now + 1000)))).Status);
        row = await _context.ServerPlayerStats.AsNoTracking().SingleAsync();
        Assert.Equal(0, row.Total);
        Assert.Equal(now + 1000, row.UpdatedAt);
    }

    [Fact]
    public async Task DeduplicatesEntriesWithinOneBatch()
    {
        var server = await AddServerAsync();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var result = await _service.IngestAsync(Batch(server.Id, DateTimeOffset.FromUnixTimeMilliseconds(now),
            Stat("minecraft:custom", "minecraft:play_time", 100, now),
            Stat("minecraft:custom", "minecraft:play_time", 250, now)));

        Assert.Equal(PlayerStatsIngestStatus.Accepted, result.Status);
        var row = await _context.ServerPlayerStats.AsNoTracking().SingleAsync();
        Assert.Equal(250, row.Total);
    }

    [Fact]
    public async Task NormalizesPlayerUuidAndSanitizesName()
    {
        var server = await AddServerAsync();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var dto = Batch(server.Id, DateTimeOffset.FromUnixTimeMilliseconds(now),
            Stat("minecraft:custom", "minecraft:play_time", 1, now));
        dto.PlayerUuid = "{" + Uuid.ToUpperInvariant() + "}";
        dto.PlayerName = "  Steve\n\u0007  Miner  ";
        dto.ReportedAt = now + 10 * 60_000;

        var result = await _service.IngestAsync(dto);

        Assert.Equal(PlayerStatsIngestStatus.Accepted, result.Status);
        var row = await _context.ServerPlayerStats.AsNoTracking().SingleAsync();
        Assert.Equal(Uuid, row.PlayerUuid);
        Assert.Equal("Steve Miner", row.PlayerName);
        Assert.InRange(row.UpdatedAt, now - 1000, now + 1000);
        Assert.InRange(row.ReceivedAt, now - 1000, now + 1000);
    }

    [Fact]
    public async Task RejectsUnknownServerWithoutWriting()
    {
        var result = await _service.IngestAsync(Batch(999, DateTimeOffset.UtcNow,
            Stat("minecraft:custom", "minecraft:play_time", 1)));

        Assert.Equal(PlayerStatsIngestStatus.ServerNotFound, result.Status);
        Assert.Equal("SERVER_NOT_FOUND", result.Error);
        Assert.Empty(await _context.ServerPlayerStats.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task RejectsMalformedBatches()
    {
        var server = await AddServerAsync();
        var now = DateTimeOffset.UtcNow;
        var validStat = Stat("minecraft:custom", "minecraft:play_time", 1);

        async Task AssertInvalid(PlayerStatsIngestDto dto)
        {
            var result = await _service.IngestAsync(dto);
            Assert.Equal(PlayerStatsIngestStatus.InvalidRequest, result.Status);
        }

        await AssertInvalid(null!);

        var badUuid = Batch(server.Id, now, validStat);
        badUuid.PlayerUuid = "not-a-uuid";
        await AssertInvalid(badUuid);

        var missingUuid = Batch(server.Id, now, validStat);
        missingUuid.PlayerUuid = " ";
        await AssertInvalid(missingUuid);

        var badName = Batch(server.Id, now, validStat);
        badName.PlayerName = " \n\u0007 ";
        await AssertInvalid(badName);

        var emptyStats = Batch(server.Id, now);
        await AssertInvalid(emptyStats);

        await AssertInvalid(Batch(server.Id, now,
            Stat("Minecraft:Custom", "minecraft:play_time", 1)));
        await AssertInvalid(Batch(server.Id, now,
            Stat("minecraft:custom", "../escape", 1)));
        await AssertInvalid(Batch(server.Id, now,
            Stat("minecraft:custom", "minecraft:deaths", -1)));
        await AssertInvalid(Batch(server.Id, now,
            Stat("minecraft:custom", "minecraft:deaths", (long)int.MaxValue + 1)));
        await AssertInvalid(Batch(server.Id, now, (PlayerStatEntryDto)null!));

        var limited = CreateService(_context, new PlayerStatsOptions { MaxStatsPerBatch = 2 });
        var tooMany = Batch(server.Id, now,
            Stat("minecraft:custom", "minecraft:play_time", 1),
            Stat("minecraft:custom", "minecraft:deaths", 1),
            Stat("minecraft:mined", "minecraft:stone", 1));
        Assert.Equal(PlayerStatsIngestStatus.InvalidRequest,
            (await limited.IngestAsync(tooMany)).Status);

        Assert.Empty(await _context.ServerPlayerStats.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task AdminQueryFiltersAndPaginatesNewestFirst()
    {
        var main = await AddServerAsync("main");
        var test = await AddServerAsync("test");
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        _context.ServerPlayerStats.AddRange(
            new ServerPlayerStat
            {
                ServerId = main.Id, PlayerUuid = Uuid, PlayerName = "Steve",
                StatType = "minecraft:custom", StatId = "minecraft:play_time",
                Total = 1200, UpdatedAt = now - 1000, ReceivedAt = now
            },
            new ServerPlayerStat
            {
                ServerId = main.Id, PlayerUuid = "22222222-2222-2222-2222-222222222222", PlayerName = "Alex",
                StatType = "minecraft:mined", StatId = "minecraft:stone",
                Total = 15, UpdatedAt = now, ReceivedAt = now
            },
            new ServerPlayerStat
            {
                ServerId = test.Id, PlayerUuid = "33333333-3333-3333-3333-333333333333", PlayerName = "Steve",
                StatType = "minecraft:custom", StatId = "minecraft:deaths",
                Total = 3, UpdatedAt = now + 1, ReceivedAt = now
            });
        await _context.SaveChangesAsync();

        var byServer = await _service.GetAsync(main.Id, null, null, 1, 10);
        Assert.Equal(2, byServer.TotalCount);
        Assert.Equal("Alex", byServer.Items[0].PlayerName);
        Assert.Equal("main", byServer.Items[0].ServerName);
        Assert.Equal(1, byServer.TotalPages);

        var byPlayer = await _service.GetAsync(null, "steve", null, 1, 10);
        Assert.Equal(2, byPlayer.TotalCount);
        Assert.All(byPlayer.Items, item => Assert.Equal("Steve", item.PlayerName));

        var byType = await _service.GetAsync(null, null, "minecraft:custom", 1, 10);
        Assert.Equal(2, byType.TotalCount);
        Assert.All(byType.Items, item => Assert.Equal("minecraft:custom", item.StatType));

        var paged = await _service.GetAsync(null, null, null, 2, 2);
        Assert.Equal(3, paged.TotalCount);
        Assert.Equal(2, paged.TotalPages);
        Assert.Single(paged.Items);
        Assert.Equal("minecraft:play_time", paged.Items[0].StatId);
    }

    [Fact]
    public async Task ProfileAggregatesAcrossServersAndNormalizesUuid()
    {
        var main = await AddServerAsync("main");
        var second = await AddServerAsync("second");
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        void Add(
            ServerManifest server,
            string playerUuid,
            string statType,
            string statId,
            long total,
            long updatedAt) =>
            _context.ServerPlayerStats.Add(new ServerPlayerStat
            {
                ServerId = server.Id,
                PlayerUuid = playerUuid,
                PlayerName = "Steve",
                StatType = statType,
                StatId = statId,
                Total = total,
                UpdatedAt = updatedAt,
                ReceivedAt = now
            });

        Add(main, Uuid, "minecraft:custom", "minecraft:play_time", 24_000, now - 300);
        Add(main, Uuid, "minecraft:custom", "minecraft:mob_kills", 10, now - 200);
        Add(main, Uuid, "minecraft:custom", "minecraft:player_kills", 2, now - 100);
        Add(main, Uuid, "minecraft:custom", "minecraft:damage_dealt", 500, now - 50);
        Add(main, Uuid, "minecraft:custom", "minecraft:damage_taken", 300, now - 40);
        Add(main, Uuid, "minecraft:custom", "minecraft:deaths", 3, now - 30);
        Add(main, Uuid, "minecraft:custom", "minecraft:walk_one_cm", 12_345, now);
        Add(main, Uuid, "minecraft:custom", "minecraft:fly_one_cm", 200_000, now);

        Add(second, Uuid, "minecraft:custom", "minecraft:play_time", 12_000, now - 400);
        Add(second, Uuid, "minecraft:custom", "minecraft:mob_kills", 5, now - 350);
        Add(second, Uuid, "minecraft:custom", "minecraft:player_kills", 1, now - 250);
        Add(second, Uuid, "minecraft:custom", "minecraft:damage_dealt", 250, now - 150);
        Add(second, Uuid, "minecraft:custom", "minecraft:damage_taken", 100, now - 120);
        Add(second, Uuid, "minecraft:custom", "minecraft:deaths", 1, now - 90);
        Add(second, Uuid, "minecraft:custom", "minecraft:walk_one_cm", 5_000, now - 10);
        Add(second, Uuid, "minecraft:custom", "minecraft:climb_one_cm", 1_000, now - 5);

        // Other stat types, unrelated IDs and other players must not leak into the profile.
        Add(main, Uuid, "minecraft:mined", "minecraft:deaths", 99, now);
        Add(main, Uuid, "minecraft:custom", "minecraft:fall_one_cm", 50_000, now);
        Add(main, "22222222-2222-2222-2222-222222222222",
            "minecraft:custom", "minecraft:deaths", 77, now);

        await _context.SaveChangesAsync();

        var stats = await _service.GetProfileAsync("{" + Uuid.ToUpperInvariant() + "}");

        Assert.True(stats.HasServerStats);
        Assert.Equal(1_800, stats.PlayTimeSeconds);
        Assert.Equal(2_183, stats.DistanceMeters);
        Assert.Equal(15, stats.MobKills);
        Assert.Equal(3, stats.PlayerKills);
        Assert.Equal(750, stats.DamageDealt);
        Assert.Equal(400, stats.DamageTaken);
        Assert.Equal(4, stats.Deaths);
        Assert.Equal(now, stats.UpdatedAt);
    }

    [Fact]
    public async Task ProfileDistanceIncludesEveryTravelModeButNotFalling()
    {
        var server = await AddServerAsync();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var distanceIds = new[]
        {
            "minecraft:walk_one_cm",
            "minecraft:sprint_one_cm",
            "minecraft:crouch_one_cm",
            "minecraft:swim_one_cm",
            "minecraft:walk_on_water_one_cm",
            "minecraft:walk_under_water_one_cm",
            "minecraft:climb_one_cm",
            "minecraft:fly_one_cm",
            "minecraft:aviate_one_cm",
            "minecraft:minecart_one_cm",
            "minecraft:boat_one_cm",
            "minecraft:pig_one_cm",
            "minecraft:horse_one_cm",
            "minecraft:strider_one_cm"
        };

        foreach (var id in distanceIds)
        {
            _context.ServerPlayerStats.Add(new ServerPlayerStat
            {
                ServerId = server.Id,
                PlayerUuid = Uuid,
                PlayerName = "Steve",
                StatType = "minecraft:custom",
                StatId = id,
                Total = 100,
                UpdatedAt = now,
                ReceivedAt = now
            });
        }

        _context.ServerPlayerStats.Add(new ServerPlayerStat
        {
            ServerId = server.Id,
            PlayerUuid = Uuid,
            PlayerName = "Steve",
            StatType = "minecraft:custom",
            StatId = "minecraft:fall_one_cm",
            Total = 50_000,
            UpdatedAt = now,
            ReceivedAt = now
        });
        await _context.SaveChangesAsync();

        var stats = await _service.GetProfileAsync(Uuid);

        Assert.True(stats.HasServerStats);
        Assert.Equal(distanceIds.Length, stats.DistanceMeters);
        Assert.Equal(now, stats.UpdatedAt);
    }

    [Fact]
    public async Task ProfileReturnsEmptySummaryWithoutRelevantRows()
    {
        var stats = await _service.GetProfileAsync(Guid.NewGuid().ToString("D"));

        Assert.False(stats.HasServerStats);
        Assert.Null(stats.UpdatedAt);
        Assert.Equal(0, stats.PlayTimeSeconds);
        Assert.Equal(0, stats.DistanceMeters);
        Assert.Equal(0, stats.MobKills);
        Assert.Equal(0, stats.PlayerKills);
        Assert.Equal(0, stats.DamageDealt);
        Assert.Equal(0, stats.DamageTaken);
        Assert.Equal(0, stats.Deaths);

        var invalid = await _service.GetProfileAsync("not-a-uuid");
        Assert.False(invalid.HasServerStats);
    }

    [Fact]
    public async Task ControllerMapsServiceResultsToHttpStatuses()
    {
        var server = await AddServerAsync();
        var controller = new UnderMineApi.Controllers.ServerPlayerStatsController(_service);
        var now = DateTimeOffset.UtcNow;

        Assert.IsType<AcceptedResult>(await controller.Ingest(
            Batch(server.Id, now, Stat("minecraft:custom", "minecraft:play_time", 1)),
            CancellationToken.None));
        Assert.IsType<NotFoundObjectResult>(await controller.Ingest(
            Batch(999, now, Stat("minecraft:custom", "minecraft:play_time", 1)),
            CancellationToken.None));
        Assert.IsType<BadRequestObjectResult>(await controller.Ingest(null, CancellationToken.None));
    }
}

public class PlayerProfileStatisticsEndpointTests : IDisposable
{
    private const string Uuid = "11111111-1111-1111-1111-111111111111";
    private readonly SqliteConnection _connection;
    private readonly AppDbContext _context;
    private readonly PlayerStatsService _playerStats;

    public PlayerProfileStatisticsEndpointTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .Options);
        _context.Database.EnsureCreated();
        _playerStats = new PlayerStatsService(
            _context,
            Microsoft.Extensions.Options.Options.Create(new PlayerStatsOptions()),
            NullLogger<PlayerStatsService>.Instance);
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task FallsBackToLegacyUserStatisticsWhenServerStatsAreMissing()
    {
        var user = await SeedUserAsync();

        using var document = await GetStatisticsAsync(user);
        var statistics = document.RootElement.GetProperty("statistics");

        Assert.Equal(15, statistics.GetProperty("playTime").GetInt64());
        Assert.Equal(4, statistics.GetProperty("murders").GetInt64());
        Assert.Equal(2, statistics.GetProperty("deaths").GetInt64());
        Assert.False(statistics.GetProperty("hasServerStats").GetBoolean());
        Assert.Equal(0, statistics.GetProperty("playTimeSeconds").GetInt64());
        Assert.Equal(0, statistics.GetProperty("distanceMeters").GetInt64());
        Assert.Equal(JsonValueKind.Null, statistics.GetProperty("updatedAt").ValueKind);
    }

    [Fact]
    public async Task ReturnsAggregatedServerStatsWithLegacyFields()
    {
        var user = await SeedUserAsync();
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

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        void AddStat(string statId, long total) =>
            _context.ServerPlayerStats.Add(new ServerPlayerStat
            {
                ServerId = server.Id,
                PlayerUuid = Uuid,
                PlayerName = "Player",
                StatType = "minecraft:custom",
                StatId = statId,
                Total = total,
                UpdatedAt = now,
                ReceivedAt = now
            });

        AddStat("minecraft:play_time", 36_000);
        AddStat("minecraft:mob_kills", 10);
        AddStat("minecraft:player_kills", 2);
        AddStat("minecraft:deaths", 5);
        AddStat("minecraft:walk_one_cm", 12_345);
        AddStat("minecraft:damage_dealt", 500);
        AddStat("minecraft:damage_taken", 250);
        await _context.SaveChangesAsync();

        using var document = await GetStatisticsAsync(user);
        var statistics = document.RootElement.GetProperty("statistics");

        Assert.Equal(30, statistics.GetProperty("playTime").GetInt64());
        Assert.Equal(12, statistics.GetProperty("murders").GetInt64());
        Assert.Equal(5, statistics.GetProperty("deaths").GetInt64());
        Assert.Equal(1_800, statistics.GetProperty("playTimeSeconds").GetInt64());
        Assert.Equal(123, statistics.GetProperty("distanceMeters").GetInt64());
        Assert.Equal(10, statistics.GetProperty("mobKills").GetInt64());
        Assert.Equal(2, statistics.GetProperty("playerKills").GetInt64());
        Assert.Equal(500, statistics.GetProperty("damageDealt").GetInt64());
        Assert.Equal(250, statistics.GetProperty("damageTaken").GetInt64());
        Assert.True(statistics.GetProperty("hasServerStats").GetBoolean());
        Assert.Equal(now, statistics.GetProperty("updatedAt").GetInt64());
    }

    private async Task<UserAccount> SeedUserAsync()
    {
        var user = new UserAccount
        {
            Uuid = Uuid,
            Username = "player",
            RealName = "Player",
            HashPassword = "not-used",
            RegDate = 100,
            Role = "user",
            IsTelegramVerified = true,
            Stats = new UserData
            {
                PlayTime = 15,
                Murders = 4,
                Deaths = 2
            }
        };
        _context.McAuthAccounts.Add(user);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        return user;
    }

    private async Task<JsonDocument> GetStatisticsAsync(UserAccount user)
    {
        var identity = new ClaimsIdentity(new[]
        {
            new Claim("UserId", user.Id.ToString()),
            new Claim(ClaimTypes.Name, user.Username)
        }, authenticationType: "test");

        var controller = new UserController(
            _context,
            NullLogger<UserController>.Instance,
            null!,
            null!,
            _playerStats)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(identity)
                }
            }
        };

        var result = await controller.GetUserStatistics();
        var ok = Assert.IsType<OkObjectResult>(result);
        var json = JsonSerializer.Serialize(
            ok.Value,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        return JsonDocument.Parse(json);
    }
}

public class PlayerStatsAuthFilterTests
{
    private static readonly string Token = new('t', 40);

    private static PlayerStatsAuthFilter CreateFilter(bool enabled, string? expectedToken = null) => new(
        Microsoft.Extensions.Options.Options.Create(new PlayerStatsOptions
        {
            Enabled = enabled,
            InternalToken = expectedToken ?? Token
        }),
        NullLogger<PlayerStatsAuthFilter>.Instance);

    private static AuthorizationFilterContext Context(string? providedToken)
    {
        var http = new DefaultHttpContext();
        if (providedToken != null)
            http.Request.Headers[PlayerStatsAuthFilter.HeaderName] = providedToken;

        return new AuthorizationFilterContext(
            new ActionContext(http, new RouteData(), new ActionDescriptor()),
            new List<IFilterMetadata>());
    }

    [Fact]
    public async Task AcceptsValidToken()
    {
        var context = Context(Token);
        await CreateFilter(enabled: true).OnAuthorizationAsync(context);
        Assert.Null(context.Result);
    }

    [Fact]
    public async Task RejectsMissingOrDifferentToken()
    {
        foreach (var token in new[] { null, "", "wrong-token", new string('c', 40) })
        {
            var context = Context(token);
            await CreateFilter(enabled: true).OnAuthorizationAsync(context);
            var result = Assert.IsType<ObjectResult>(context.Result);
            Assert.Equal(StatusCodes.Status401Unauthorized, result.StatusCode);
        }
    }

    [Fact]
    public async Task ReturnsUnavailableWhenDisabled()
    {
        var context = Context(Token);
        await CreateFilter(enabled: false).OnAuthorizationAsync(context);
        var result = Assert.IsType<ObjectResult>(context.Result);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, result.StatusCode);
    }
}

public class PlayerStatsRetentionServiceTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly ServiceProvider _provider;
    private readonly AppDbContext _context;

    public PlayerStatsRetentionServiceTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(options => options.UseSqlite(_connection));
        _provider = services.BuildServiceProvider();

        _context = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .Options);
        _context.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _context.Dispose();
        _provider.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task DeletesOnlyRowsReceivedBeforeRetentionCutoff()
    {
        var server = new ServerManifest
        {
            ServerName = "main", AppVersion = "1.21.1", LoaderType = "neoforge",
            IpAddress = "127.0.0.1", IsActive = true
        };
        _context.ServerManifests.Add(server);
        await _context.SaveChangesAsync();

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _context.ServerPlayerStats.AddRange(
            new ServerPlayerStat
            {
                ServerId = server.Id, PlayerUuid = "11111111-1111-1111-1111-111111111111",
                PlayerName = "Old", StatType = "minecraft:custom", StatId = "minecraft:play_time",
                Total = 1, UpdatedAt = now, ReceivedAt = now - 31L * 24 * 60 * 60 * 1000
            },
            new ServerPlayerStat
            {
                ServerId = server.Id, PlayerUuid = "22222222-2222-2222-2222-222222222222",
                PlayerName = "New", StatType = "minecraft:custom", StatId = "minecraft:play_time",
                Total = 2, UpdatedAt = now, ReceivedAt = now
            });
        await _context.SaveChangesAsync();

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["PlayerStats:RetentionDays"] = "30",
                ["PlayerStats:RetentionIntervalHours"] = "24"
            })
            .Build();
        var retention = new PlayerStatsRetentionService(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            configuration,
            NullLogger<PlayerStatsRetentionService>.Instance);

        var deleted = await retention.CleanupAsync(CancellationToken.None);

        Assert.Equal(1, deleted);
        var remaining = await _context.ServerPlayerStats.AsNoTracking().SingleAsync();
        Assert.Equal("New", remaining.PlayerName);
    }
}
