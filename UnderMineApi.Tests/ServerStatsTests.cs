using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using UnderMineApi.Data;
using UnderMineApi.Models;
using UnderMineApi.Services;
using Xunit;

namespace UnderMineApi.Tests;

public class MinecraftMetricsParserTests
{
    [Fact]
    public void ParsesCpburnzExporterOutput()
    {
        var now = 1_800_000_000L;
        const string text = """
            # HELP mc_player_list The players connected to the server.
            # TYPE mc_player_list gauge
            mc_player_list{id="11111111-1111-1111-1111-111111111111",name="Dev",} 1.0
            mc_player_list{id="22222222-2222-2222-2222-222222222222",name="Alex",} 1.0
            # HELP mc_server_tick_seconds Stats on server tick times.
            # TYPE mc_server_tick_seconds histogram
            mc_server_tick_seconds_bucket{le="0.01",} 19.0
            mc_server_tick_seconds_count 200.0
            mc_server_tick_seconds_sum 9.5
            # HELP process_start_time_seconds Start time of the process.
            # TYPE process_start_time_seconds gauge
            process_start_time_seconds 1799996400.0
            """;

        var snapshot = MinecraftMetricsParser.Parse(text, now);

        Assert.NotNull(snapshot);
        Assert.True(snapshot!.HasPlayersMetric);
        Assert.Equal(2, snapshot.PlayersOnline);
        Assert.Null(snapshot.PlayersMax);
        Assert.Null(snapshot.Tps);
        Assert.Equal(200, snapshot.TickCount);
        Assert.Equal(9.5, snapshot.TickSum);
        Assert.Equal(3600, snapshot.UptimeSeconds);
    }

    [Fact]
    public void ParsesPaperPluginTpsAndMspt()
    {
        const string text = """
            # TYPE mc_tps gauge
            mc_tps{window="5m",} 19.4
            mc_tps{window="1m",} 19.8
            mc_players_online 5
            mc_players_max 20
            mc_mspt_milliseconds 51.2
            """;

        var snapshot = MinecraftMetricsParser.Parse(text, 1_800_000_000);

        Assert.NotNull(snapshot);
        Assert.Equal(5, snapshot!.PlayersOnline);
        Assert.Equal(20, snapshot.PlayersMax);
        Assert.Equal(19.8, snapshot.Tps);
        Assert.Equal(51.2, snapshot.Mspt);
    }

    [Fact]
    public void DetectsPlayerListTypeEvenWhenNoPlayersAreOnline()
    {
        const string text = """
            # TYPE mc_player_list gauge
            # TYPE process_start_time_seconds gauge
            process_start_time_seconds 1800000000
            """;

        var snapshot = MinecraftMetricsParser.Parse(text, 1_800_000_000);

        Assert.NotNull(snapshot);
        Assert.True(snapshot!.HasPlayersMetric);
        Assert.Equal(0, snapshot.PlayersOnline);
        Assert.Equal(0, snapshot.UptimeSeconds);
    }
}

public class MinecraftMetricsServiceTests
{
    [Fact]
    public void CalculatesTpsFromTickCounterDelta()
    {
        var snapshot = new MinecraftMetricsSnapshot(
            HasPlayersMetric: true,
            PlayersOnline: null,
            PlayersMax: null,
            Tps: null,
            Mspt: null,
            UptimeSeconds: null,
            TickCount: 200,
            TickSum: 10);

        var (tps, mspt) = MinecraftMetricsService.ResolveTps(
            snapshot,
            previousTickCount: 100,
            previousTickSum: 5,
            previousCheckedAt: 1_800_000_000,
            now: 1_800_000_010);

        Assert.Equal(10, tps!.Value, 3);
        Assert.Equal(50, mspt!.Value, 3);
    }

    [Fact]
    public void FallsBackToLifetimeTickAverageOnFirstScrape()
    {
        var snapshot = new MinecraftMetricsSnapshot(
            HasPlayersMetric: false,
            PlayersOnline: null,
            PlayersMax: null,
            Tps: null,
            Mspt: null,
            UptimeSeconds: null,
            TickCount: 200,
            TickSum: 4);

        var (tps, mspt) = MinecraftMetricsService.ResolveTps(
            snapshot, null, null, null, 1_800_000_000);

        Assert.Equal(20, tps!.Value, 3);
        Assert.Equal(20, mspt!.Value, 3);
    }

    [Fact]
    public void KeepsPluginReportedTps()
    {
        var snapshot = new MinecraftMetricsSnapshot(
            HasPlayersMetric: false,
            PlayersOnline: null,
            PlayersMax: null,
            Tps: 19.7,
            Mspt: null,
            UptimeSeconds: null,
            TickCount: 100,
            TickSum: 5);

        var (tps, mspt) = MinecraftMetricsService.ResolveTps(
            snapshot, 90, 4, 1_800_000_000, 1_800_000_010);

        Assert.Equal(19.7, tps!.Value, 3);
        Assert.NotNull(mspt);
    }
}

public class ServerStatusStatisticsTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly AppDbContext _context;
    private readonly FakePingService _ping = new();
    private readonly FakeMetricsService _metrics = new();

    public ServerStatusStatisticsTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .Options;

        _context = new AppDbContext(options);
        _context.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    private ServerStatusService CreateService() => new(
        _context,
        _ping,
        _metrics,
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ServerPing:Concurrency"] = "4"
            })
            .Build(),
        NullLogger<ServerStatusService>.Instance);

    private async Task<ServerManifest> AddServerAsync()
    {
        var server = new ServerManifest
        {
            ServerName = "main",
            AppVersion = "1.21.1",
            LoaderType = "neoforge",
            IpAddress = "127.0.0.1",
            IsActive = true,
            MetricsUrl = "https://example.com/metrics"
        };

        _context.ServerManifests.Add(server);
        await _context.SaveChangesAsync();
        return server;
    }

    [Fact]
    public async Task PersistsStatusAndSampleForOnlineServer()
    {
        var server = await AddServerAsync();
        _ping.Result = new MinecraftPingResult(
            IsOnline: true,
            PlayersOnline: 7,
            PlayersMax: 20,
            VersionName: "1.21.1",
            Motd: "Test",
            LatencyMs: 42,
            Error: null);
        _metrics.Result = new MinecraftMetricsResult(
            Success: true,
            PlayersOnline: 7,
            PlayersMax: 20,
            Tps: 19.6,
            Mspt: 51,
            UptimeSeconds: 3600,
            TickCount: 200,
            TickSum: 10,
            Error: null);

        var result = await CreateService().PingServerAsync(server.Id);

        Assert.NotNull(result);
        Assert.True(result!.IsOnline);
        Assert.Equal(19.6, result.Tps);
        Assert.Equal(3600, result.UptimeSeconds);
        Assert.NotNull(result.ApiUptimeSeconds);

        var status = await _context.ServerStatuses.AsNoTracking().SingleAsync();
        Assert.True(status.IsOnline);
        Assert.Equal(19.6, status.Tps);
        Assert.Equal(3600, status.UptimeSeconds);
        Assert.NotNull(status.OnlineSince);
        Assert.Null(status.MetricsError);

        var sample = await _context.ServerMetricSamples.AsNoTracking().SingleAsync();
        Assert.Equal(server.Id, sample.ServerId);
        Assert.True(sample.IsOnline);
        Assert.Equal(7, sample.PlayersOnline);
        Assert.Equal(19.6, sample.Tps);
        Assert.NotNull(sample.ApiUptimeSeconds);
    }

    [Fact]
    public async Task KeepsLastMetricsButMarksErrorWhenScrapeFails()
    {
        var server = await AddServerAsync();
        _ping.Result = new MinecraftPingResult(true, 7, 20, "1.21.1", "Test", 42, null);
        _metrics.Result = new MinecraftMetricsResult(true, 7, 20, 19.6, 51, 3600, 200, 10, null);

        var service = CreateService();
        await service.PingServerAsync(server.Id);

        _ping.Result = new MinecraftPingResult(false, null, null, null, null, null, "Connection refused.");
        _metrics.Result = MinecraftMetricsResult.Failed("Timeout while reading the metrics endpoint.");
        await service.PingServerAsync(server.Id);

        var status = await _context.ServerStatuses.AsNoTracking().SingleAsync();
        Assert.False(status.IsOnline);
        Assert.Null(status.OnlineSince);
        Assert.Equal("Connection refused.", status.LastError);
        Assert.Equal(19.6, status.Tps);
        Assert.Equal(3600, status.UptimeSeconds);
        Assert.Equal("Timeout while reading the metrics endpoint.", status.MetricsError);
        Assert.Equal(2, await _context.ServerMetricSamples.CountAsync());
    }

    [Fact]
    public async Task ReturnsOnlyActiveServersFromStatusQuery()
    {
        var active = await AddServerAsync();
        _context.ServerManifests.Add(new ServerManifest
        {
            ServerName = "hidden",
            AppVersion = "1.21.1",
            LoaderType = "neoforge",
            IpAddress = "127.0.0.1",
            IsActive = false
        });
        await _context.SaveChangesAsync();

        var statuses = await CreateService().GetActiveStatusesAsync();

        Assert.Single(statuses);
        Assert.Equal(active.Id, statuses[0].ServerId);
    }

    private sealed class FakePingService : IMinecraftServerPingService
    {
        public MinecraftPingResult Result { get; set; } = new(
            true, 0, 20, "1.21.1", "Test", 10, null);

        public Task<MinecraftPingResult> PingAsync(string address, CancellationToken ct = default) =>
            Task.FromResult(Result);
    }

    private sealed class FakeMetricsService : IMinecraftMetricsService
    {
        public MinecraftMetricsResult Result { get; set; } =
            MinecraftMetricsResult.Failed("not configured");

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

public class ServerStatsServiceTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly AppDbContext _context;

    public ServerStatsServiceTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .Options;

        _context = new AppDbContext(options);
        _context.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task BuildsSummaryAndDownsampledSeries()
    {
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

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        for (var i = 0; i < 10; i++)
        {
            _context.ServerMetricSamples.Add(new ServerMetricSample
            {
                ServerId = server.Id,
                RecordedAt = now - (9 - i) * 600,
                IsOnline = i != 3,
                PlayersOnline = i,
                PlayersMax = 20,
                Tps = 20 - i * 0.2,
                Mspt = 50,
                UptimeSeconds = 3600 + i * 600,
                ApiUptimeSeconds = 600 + i * 600,
                LatencyMs = 40
            });
        }

        await _context.SaveChangesAsync();

        var service = new ServerStatsService(
            _context,
            new ConfigurationBuilder().Build());

        var stats = await service.GetStatsAsync(server.Id, hours: 24);

        Assert.NotNull(stats);
        Assert.Equal(server.Id, stats!.ServerId);
        Assert.Equal(10, stats.Summary.SampleCount);
        Assert.Equal(4.5, stats.Summary.AverageOnline!.Value, 3);
        Assert.Equal(9, stats.Summary.PeakOnline);
        Assert.Equal(90, stats.Summary.UptimePercent!.Value, 3);
        Assert.NotNull(stats.Summary.AverageTps);
        Assert.Equal(10, stats.Series.Count);
        Assert.Equal(24, stats.Summary.WindowHours);
    }

    [Fact]
    public async Task AdminSummaryAggregateQueryTranslates()
    {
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

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        _context.ServerMetricSamples.AddRange(
            new ServerMetricSample
            {
                ServerId = server.Id,
                RecordedAt = now - 60,
                IsOnline = true,
                PlayersOnline = 4,
                PlayersMax = 20
            },
            new ServerMetricSample
            {
                ServerId = server.Id,
                RecordedAt = now,
                IsOnline = false,
                PlayersOnline = null,
                PlayersMax = null
            });
        await _context.SaveChangesAsync();

        var cutoff = now - 86_400;
        var rows = await _context.ServerMetricSamples
            .AsNoTracking()
            .Where(s => s.RecordedAt >= cutoff)
            .GroupBy(s => s.ServerId)
            .Select(g => new
            {
                ServerId = g.Key,
                AverageOnline = g.Average(s => (double)(s.PlayersOnline ?? 0)),
                PeakOnline = g.Max(s => s.PlayersOnline ?? 0),
                SampleCount = g.Count(),
                OnlineCount = g.Count(s => s.IsOnline)
            })
            .ToListAsync();

        var row = Assert.Single(rows);
        Assert.Equal(server.Id, row.ServerId);
        Assert.Equal(2, row.AverageOnline, 3);
        Assert.Equal(4, row.PeakOnline);
        Assert.Equal(2, row.SampleCount);
        Assert.Equal(1, row.OnlineCount);
    }

    [Fact]
    public async Task DownsamplesLongSeriesToConfiguredLimit()
    {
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

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        for (var i = 0; i < 120; i++)
        {
            _context.ServerMetricSamples.Add(new ServerMetricSample
            {
                ServerId = server.Id,
                RecordedAt = now - (119 - i) * 60,
                IsOnline = true,
                PlayersOnline = i % 20,
                PlayersMax = 20,
                Tps = 20,
                Mspt = 50,
                UptimeSeconds = 3600 + i * 60,
                ApiUptimeSeconds = 3600 + i * 60,
                LatencyMs = 40
            });
        }

        await _context.SaveChangesAsync();

        var service = new ServerStatsService(
            _context,
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ServerStats:MaxSeriesPoints"] = "50"
                })
                .Build());

        var stats = await service.GetStatsAsync(server.Id, hours: 24);

        Assert.NotNull(stats);
        Assert.Equal(120, stats!.Summary.SampleCount);
        Assert.Equal(50, stats.Series.Count);
    }
}
