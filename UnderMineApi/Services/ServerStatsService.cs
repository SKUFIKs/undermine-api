using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using UnderMineApi.Data;
using UnderMineApi.DTOs;
using UnderMineApi.Models;

namespace UnderMineApi.Services;

/// <summary>
/// Builds the admin statistics view from <c>server_metric_samples</c>: aggregate values for
/// the selected window plus a downsampled series for charts.
/// </summary>
public sealed class ServerStatsService
{
    private readonly AppDbContext _context;
    private readonly int _maxSeriesPoints;

    public ServerStatsService(AppDbContext context, IConfiguration configuration)
    {
        _context = context;
        _maxSeriesPoints = Math.Clamp(
            configuration.GetValue("ServerStats:MaxSeriesPoints", 400), 50, 2000);
    }

    public async Task<ServerStatsDto?> GetStatsAsync(
        long serverId,
        int hours,
        CancellationToken cancellationToken = default)
    {
        hours = Math.Clamp(hours, 1, 168);

        var server = await _context.ServerManifests
            .AsNoTracking()
            .Include(s => s.Status)
            .FirstOrDefaultAsync(s => s.Id == serverId, cancellationToken);

        if (server == null)
            return null;

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var cutoff = now - hours * 3600L;

        var samples = await _context.ServerMetricSamples
            .AsNoTracking()
            .Where(s => s.ServerId == serverId && s.RecordedAt >= cutoff)
            .OrderBy(s => s.RecordedAt)
            .ToListAsync(cancellationToken);

        var status = ServerStatusDto.From(server, server.Status, now);

        return new ServerStatsDto
        {
            ServerId = status.ServerId,
            ServerName = status.ServerName,
            Address = status.Address,
            MetricsUrl = server.MetricsUrl,
            MetricsConfigured = status.MetricsConfigured,
            IsOnline = status.IsOnline,
            PlayersOnline = status.PlayersOnline,
            PlayersMax = status.PlayersMax,
            VersionName = status.VersionName,
            Motd = status.Motd,
            Tps = status.Tps,
            Mspt = status.Mspt,
            UptimeSeconds = status.UptimeSeconds,
            ApiUptimeSeconds = status.ApiUptimeSeconds,
            LatencyMs = status.LatencyMs,
            OnlineSince = status.OnlineSince,
            LastCheckedAt = status.LastCheckedAt,
            LastSuccessAt = status.LastSuccessAt,
            MetricsCheckedAt = status.MetricsCheckedAt,
            MetricsLastSuccessAt = status.MetricsLastSuccessAt,
            MetricsError = status.MetricsError,
            Summary = BuildSummary(samples, hours),
            Series = Downsample(samples, _maxSeriesPoints)
        };
    }

    private static ServerStatsSummaryDto BuildSummary(
        IReadOnlyList<ServerMetricSample> samples,
        int hours)
    {
        var tpsValues = samples
            .Where(s => s.Tps.HasValue)
            .Select(s => s.Tps!.Value)
            .ToList();

        return new ServerStatsSummaryDto
        {
            WindowHours = hours,
            SampleCount = samples.Count,
            AverageOnline = samples.Count > 0
                ? samples.Average(s => (double)(s.PlayersOnline ?? 0))
                : null,
            PeakOnline = samples.Count > 0
                ? samples.Max(s => s.PlayersOnline ?? 0)
                : null,
            AverageTps = tpsValues.Count > 0 ? tpsValues.Average() : null,
            MinTps = tpsValues.Count > 0 ? tpsValues.Min() : null,
            UptimePercent = samples.Count > 0
                ? 100.0 * samples.Count(s => s.IsOnline) / samples.Count
                : null
        };
    }

    private static IReadOnlyList<ServerStatsPointDto> Downsample(
        IReadOnlyList<ServerMetricSample> samples,
        int maxPoints)
    {
        if (samples.Count == 0)
            return Array.Empty<ServerStatsPointDto>();

        if (samples.Count <= maxPoints)
            return samples.Select(MapPoint).ToList();

        var first = samples[0].RecordedAt;
        var last = samples[^1].RecordedAt;
        var span = Math.Max(1, last - first + 1);
        var bucketSize = Math.Max(1L, (long)Math.Ceiling(span / (double)maxPoints));

        return samples
            .GroupBy(s => (s.RecordedAt - first) / bucketSize)
            .OrderBy(g => g.Key)
            .Select(g => MapBucket(g.ToList()))
            .ToList();
    }

    private static ServerStatsPointDto MapPoint(ServerMetricSample sample) => new()
    {
        Timestamp = sample.RecordedAt,
        IsOnline = sample.IsOnline,
        PlayersOnline = sample.PlayersOnline,
        PlayersMax = sample.PlayersMax,
        Tps = sample.Tps,
        Mspt = sample.Mspt,
        UptimeSeconds = sample.UptimeSeconds,
        ApiUptimeSeconds = sample.ApiUptimeSeconds,
        LatencyMs = sample.LatencyMs
    };

    private static ServerStatsPointDto MapBucket(IReadOnlyList<ServerMetricSample> bucket) => new()
    {
        Timestamp = (long)bucket.Average(s => s.RecordedAt),
        IsOnline = bucket.Any(s => s.IsOnline),
        PlayersOnline = AverageInt(bucket.Select(s => s.PlayersOnline)),
        PlayersMax = bucket.Max(s => s.PlayersMax),
        Tps = AverageDouble(bucket.Select(s => s.Tps)),
        Mspt = AverageDouble(bucket.Select(s => s.Mspt)),
        UptimeSeconds = LastValue(bucket, s => s.UptimeSeconds),
        ApiUptimeSeconds = LastValue(bucket, s => s.ApiUptimeSeconds),
        LatencyMs = AverageInt(bucket.Select(s => s.LatencyMs))
    };

    private static int? AverageInt(IEnumerable<int?> values)
    {
        var present = values.Where(v => v.HasValue).Select(v => v!.Value).ToList();
        return present.Count == 0 ? null : (int)Math.Round(present.Average());
    }

    private static double? AverageDouble(IEnumerable<double?> values)
    {
        var present = values.Where(v => v.HasValue).Select(v => v!.Value).ToList();
        return present.Count == 0 ? null : present.Average();
    }

    private static T? LastValue<T>(IEnumerable<ServerMetricSample> bucket, Func<ServerMetricSample, T?> selector)
        where T : struct
    {
        foreach (var sample in bucket.Reverse())
        {
            var value = selector(sample);
            if (value.HasValue)
                return value;
        }

        return null;
    }
}
