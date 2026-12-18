using System.Globalization;
using UnderMineApi.Models;

namespace UnderMineApi.Services;

public sealed record TimeZoneOption(string Id, string Label);

public static class TimeZoneResolver
{
    private static readonly string[] CommonIds =
    {
        "UTC",
        "Europe/Kaliningrad",
        "Europe/Moscow",
        "Europe/Samara",
        "Asia/Yekaterinburg",
        "Asia/Omsk",
        "Asia/Krasnoyarsk",
        "Asia/Irkutsk",
        "Asia/Yakutsk",
        "Asia/Vladivostok",
        "Asia/Magadan",
        "Asia/Kamchatka"
    };

    public static bool TryNormalize(string? raw, out string normalized, out string? error)
    {
        normalized = string.Empty;
        error = null;
        var value = (raw ?? string.Empty).Trim();
        if (value.Length == 0)
        {
            error = "Time zone is required.";
            return false;
        }

        if (value.Length > 100 || value.Any(char.IsControl))
        {
            error = "Time zone must be at most 100 printable characters.";
            return false;
        }

        var candidate = value;
        if (!string.Equals(candidate, "UTC", StringComparison.OrdinalIgnoreCase) &&
            TimeZoneInfo.TryConvertWindowsIdToIanaId(candidate, out var converted) &&
            !string.IsNullOrWhiteSpace(converted))
        {
            candidate = converted;
        }

        if (Find(candidate) == null)
        {
            error = "Unknown time zone. Use an IANA id such as Asia/Yekaterinburg.";
            return false;
        }

        normalized = string.Equals(candidate, "UTC", StringComparison.OrdinalIgnoreCase)
            ? "UTC"
            : candidate;
        return true;
    }

    public static string NormalizeOrDefault(string? raw) =>
        TryNormalize(raw, out var normalized, out _)
            ? normalized
            : TimeZoneDefaults.DefaultTimeZoneId;

    public static TimeZoneInfo Resolve(string? raw)
    {
        if (TryNormalize(raw, out var normalized, out _))
        {
            return Find(normalized) ?? TimeZoneInfo.Utc;
        }

        return Find(TimeZoneDefaults.DefaultTimeZoneId) ?? TimeZoneInfo.Utc;
    }

    public static IReadOnlyList<TimeZoneOption> BuildOptions(string? current)
    {
        var ids = new List<string>(CommonIds);
        var resolvedCurrent = NormalizeOrDefault(current);
        if (!ids.Contains(resolvedCurrent, StringComparer.Ordinal))
            ids.Add(resolvedCurrent);

        var now = DateTimeOffset.UtcNow;
        return ids.Select(id =>
        {
            var zone = Resolve(id);
            return new TimeZoneOption(id, $"{id} ({FormatOffset(zone, now)})");
        }).ToList();
    }

    public static string FormatDateTime(long unixSeconds, TimeZoneInfo zone) =>
        FormatDateTime(DateTimeOffset.FromUnixTimeSeconds(unixSeconds), zone);

    public static string FormatDateTime(DateTimeOffset instant, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(instant, zone);
        return local.ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture) +
               " " + FormatOffset(zone, instant);
    }

    public static string FormatClock(DateTimeOffset instant, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(instant, zone);
        return local.ToString("HH:mm:ss", CultureInfo.InvariantCulture) +
               " " + FormatOffset(zone, instant);
    }

    public static long StartOfDayUnix(DateTimeOffset utcNow, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(utcNow, zone);
        var localDate = DateTime.SpecifyKind(local.Date, DateTimeKind.Unspecified);
        var utcStart = TimeZoneInfo.ConvertTimeToUtc(localDate, zone);
        return new DateTimeOffset(utcStart, TimeSpan.Zero).ToUnixTimeSeconds();
    }

    public static string FormatOffset(TimeZoneInfo zone, DateTimeOffset instant)
    {
        var offset = zone.GetUtcOffset(instant);
        if (offset == TimeSpan.Zero)
            return "UTC";

        var sign = offset < TimeSpan.Zero ? "-" : "+";
        var absolute = offset.Duration();
        return $"UTC{sign}{absolute.Hours:00}:{absolute.Minutes:00}";
    }

    private static TimeZoneInfo? Find(string id)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (TimeZoneNotFoundException)
        {
        }
        catch (InvalidTimeZoneException)
        {
        }

        if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var windowsId))
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(windowsId);
            }
            catch (TimeZoneNotFoundException)
            {
            }
            catch (InvalidTimeZoneException)
            {
            }
        }

        if (TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var ianaId))
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(ianaId);
            }
            catch (TimeZoneNotFoundException)
            {
            }
            catch (InvalidTimeZoneException)
            {
            }
        }

        return null;
    }
}
