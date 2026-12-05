using System.Globalization;

namespace UnderMineApi.Services;

/// <summary>
/// Values extracted from a Prometheus exporter response. The Minecraft Prometheus Exporter
/// (cpburnz) exposes <c>mc_player_list</c>, <c>mc_server_tick_seconds_*</c> and the standard
/// <c>process_start_time_seconds</c>; Paper plugin exporters additionally expose
/// <c>mc_tps</c> / <c>mc_mspt_milliseconds</c>.
/// </summary>
public sealed record MinecraftMetricsSnapshot(
    bool HasPlayersMetric,
    int? PlayersOnline,
    int? PlayersMax,
    double? Tps,
    double? Mspt,
    long? UptimeSeconds,
    double? TickCount,
    double? TickSum);

public static class MinecraftMetricsParser
{
    public static MinecraftMetricsSnapshot? Parse(string? text, long now)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var sawMetric = false;
        var hasPlayerList = false;
        var playerListCount = 0;
        int? playersOnline = null;
        int? playersMax = null;
        double? tps1m = null;
        double? tps5m = null;
        double? tps15m = null;
        double? tpsAny = null;
        double? mspt = null;
        double? uptimeSeconds = null;
        double? processStart = null;
        double? tickCount = null;
        double? tickSum = null;

        foreach (var rawLine in text.AsSpan().EnumerateLines())
        {
            var line = rawLine.Trim();
            if (line.IsEmpty)
                continue;

            if (line[0] == '#')
            {
                if (line.StartsWith("# TYPE mc_player_list ", StringComparison.Ordinal))
                    hasPlayerList = true;
                continue;
            }

            var brace = line.IndexOf('{');
            ReadOnlySpan<char> name;
            ReadOnlySpan<char> labels;
            ReadOnlySpan<char> rest;

            if (brace >= 0)
            {
                var close = line[(brace + 1)..].IndexOf('}');
                if (close < 0)
                    continue;

                name = line[..brace].Trim();
                labels = line[(brace + 1)..(brace + 1 + close)];
                rest = line[(brace + 2 + close)..];
            }
            else
            {
                var separator = IndexOfWhitespace(line);
                if (separator < 0)
                    continue;

                name = line[..separator];
                labels = ReadOnlySpan<char>.Empty;
                rest = line[separator..];
            }

            if (!TryReadValue(rest, out var value))
                continue;

            sawMetric = true;

            if (name.SequenceEqual("mc_player_list"))
            {
                hasPlayerList = true;
                playerListCount++;
            }
            else if (name.SequenceEqual("mc_players_online"))
            {
                playersOnline = ToInt(value);
            }
            else if (name.SequenceEqual("mc_players_max"))
            {
                playersMax = ToInt(value);
            }
            else if (name.SequenceEqual("mc_tps"))
            {
                var window = ReadLabel(labels, "window");
                if (window.Equals("1m", StringComparison.OrdinalIgnoreCase))
                    tps1m = value;
                else if (window.Equals("5m", StringComparison.OrdinalIgnoreCase))
                    tps5m = value;
                else if (window.Equals("15m", StringComparison.OrdinalIgnoreCase))
                    tps15m = value;
                else if (window.Length == 0)
                    tpsAny = value;
            }
            else if (name.SequenceEqual("mc_mspt") ||
                     name.SequenceEqual("mc_mspt_milliseconds"))
            {
                mspt = value;
            }
            else if (name.SequenceEqual("mc_uptime_seconds"))
            {
                uptimeSeconds = value;
            }
            else if (name.SequenceEqual("process_start_time_seconds"))
            {
                processStart = value;
            }
            else if (name.SequenceEqual("mc_server_tick_seconds_count"))
            {
                tickCount = value;
            }
            else if (name.SequenceEqual("mc_server_tick_seconds_sum"))
            {
                tickSum = value;
            }
        }

        if (!sawMetric)
            return null;

        if (playersOnline == null && hasPlayerList)
            playersOnline = playerListCount;

        long? uptime = null;
        if (uptimeSeconds.HasValue)
        {
            uptime = Math.Max(0, (long)Math.Round(uptimeSeconds.Value));
        }
        else if (processStart.HasValue && processStart.Value > 0)
        {
            uptime = Math.Max(0, now - (long)Math.Round(processStart.Value));
        }

        return new MinecraftMetricsSnapshot(
            HasPlayersMetric: hasPlayerList || playersOnline != null || playersMax != null,
            PlayersOnline: playersOnline,
            PlayersMax: playersMax,
            Tps: tps1m ?? tps5m ?? tps15m ?? tpsAny,
            Mspt: mspt,
            UptimeSeconds: uptime,
            TickCount: tickCount,
            TickSum: tickSum);
    }

    private static bool TryReadValue(ReadOnlySpan<char> rest, out double value)
    {
        var start = 0;
        while (start < rest.Length && char.IsWhiteSpace(rest[start]))
            start++;

        var end = start;
        while (end < rest.Length && !char.IsWhiteSpace(rest[end]))
            end++;

        value = 0;
        if (end <= start)
            return false;

        if (!double.TryParse(
                rest[start..end],
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out value))
        {
            return false;
        }

        return double.IsFinite(value);
    }

    private static int? ToInt(double value) =>
        value is >= int.MinValue and <= int.MaxValue
            ? (int)Math.Round(value)
            : null;

    private static string ReadLabel(ReadOnlySpan<char> labels, string name)
    {
        var marker = name + "=\"";
        var start = labels.IndexOf(marker.AsSpan(), StringComparison.Ordinal);
        if (start < 0)
            return string.Empty;

        start += marker.Length;
        var end = labels[start..].IndexOf('"');
        return end < 0 ? string.Empty : labels.Slice(start, end).ToString();
    }

    private static int IndexOfWhitespace(ReadOnlySpan<char> value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsWhiteSpace(value[i]))
                return i;
        }

        return -1;
    }
}
