using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using UnderMineApi.Controllers;
using UnderMineApi.DTOs;
using UnderMineApi.Models;
using UnderMineApi.Services;
using Xunit;

namespace UnderMineApi.Tests;

public sealed class TimeZoneTests
{
    [Theory]
    [InlineData("UTC", "UTC")]
    [InlineData("utc", "UTC")]
    [InlineData("Asia/Yekaterinburg", "Asia/Yekaterinburg")]
    [InlineData(" Europe/Moscow ", "Europe/Moscow")]
    public void TryNormalize_AcceptsIanaIds(string input, string expected)
    {
        Assert.True(TimeZoneResolver.TryNormalize(input, out var normalized, out var error));
        Assert.Null(error);
        Assert.Equal(expected, normalized);
    }

    [Fact]
    public void TryNormalize_ConvertsWindowsIds()
    {
        Assert.True(TimeZoneResolver.TryNormalize(
            "Ekaterinburg Standard Time",
            out var normalized,
            out var error));
        Assert.Null(error);
        Assert.Equal("Asia/Yekaterinburg", normalized);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Mars/Olympus")]
    [InlineData("Europe/\u0001Moscow")]
    public void TryNormalize_RejectsInvalidValues(string? input)
    {
        Assert.False(TimeZoneResolver.TryNormalize(input, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void NormalizeOrDefault_FallsBackToDefault()
    {
        Assert.Equal(TimeZoneDefaults.DefaultTimeZoneId, TimeZoneResolver.NormalizeOrDefault(null));
        Assert.Equal(TimeZoneDefaults.DefaultTimeZoneId, TimeZoneResolver.NormalizeOrDefault("invalid/zone"));
    }

    [Fact]
    public void FormatDateTime_UsesConfiguredZoneAndOffset()
    {
        var instant = DateTimeOffset.Parse("2026-12-18T10:15:00Z");
        var zone = TimeZoneResolver.Resolve("Asia/Yekaterinburg");

        Assert.Equal("18.12.2026 15:15 UTC+05:00", TimeZoneResolver.FormatDateTime(instant, zone));
        Assert.Equal("10:15:00 UTC", TimeZoneResolver.FormatClock(instant, TimeZoneInfo.Utc));
        Assert.Equal("15:15:00 UTC+05:00", TimeZoneResolver.FormatClock(instant, zone));
    }

    [Fact]
    public void StartOfDayUnix_UsesLocalMidnight()
    {
        var zone = TimeZoneResolver.Resolve("Asia/Yekaterinburg");
        var now = DateTimeOffset.Parse("2026-12-18T20:00:00Z"); // 2026-12-19 01:00 local
        var start = DateTimeOffset.Parse("2026-12-18T19:00:00Z").ToUnixTimeSeconds(); // 2026-12-19 00:00 local

        Assert.Equal(start, TimeZoneResolver.StartOfDayUnix(now, zone));
        Assert.Equal(
            DateTimeOffset.Parse("2026-12-18T00:00:00Z").ToUnixTimeSeconds(),
            TimeZoneResolver.StartOfDayUnix(now, TimeZoneInfo.Utc));
    }

    [Fact]
    public async Task SettingsService_UpdatesAuditAndCache_AndRejectsInvalidZone()
    {
        using var env = new ApplicationTestEnvironment();
        await env.Cache.RefreshCacheAsync();
        Assert.Equal(TimeZoneDefaults.DefaultTimeZoneId, env.Cache.TimeZoneId);

        var service = new TimeZoneSettingsService(
            env.Context,
            env.Cache,
            env.Audit,
            NullLogger<TimeZoneSettingsService>.Instance);

        var initial = await service.GetAsync();
        Assert.Equal(TimeZoneDefaults.DefaultTimeZoneId, initial.TimeZone);
        Assert.Contains(initial.Options, option => option.Id == "Asia/Yekaterinburg");
        Assert.Contains(initial.Options, option => option.Id == "Europe/Moscow");

        var updated = await service.UpdateAsync("Europe/Moscow", "admin");
        Assert.Equal("Europe/Moscow", updated.TimeZone);
        Assert.Equal("Europe/Moscow", env.Cache.TimeZoneId);

        var stored = await env.Context.GlobalSettings
            .AsNoTracking()
            .SingleAsync(setting => setting.Key == TimeZoneDefaults.SettingKey);
        Assert.Equal("Europe/Moscow", stored.Value);

        var audit = await env.Context.AdminAudits
            .AsNoTracking()
            .SingleAsync(item => item.Action == "update_time_zone");
        Assert.Equal("admin", audit.Actor);
        Assert.Contains("Europe/Moscow", audit.Details ?? string.Empty);

        var exception = await Assert.ThrowsAsync<TimeZoneSettingsException>(
            () => service.UpdateAsync("Not/AZone", "admin"));
        Assert.Equal("INVALID_TIME_ZONE", exception.ErrorCode);
        Assert.Equal("Europe/Moscow", env.Cache.TimeZoneId);
    }

    [Fact]
    public async Task InternalConfigController_ReturnsCachedTimeZone()
    {
        using var env = new ApplicationTestEnvironment();
        var service = new TimeZoneSettingsService(
            env.Context,
            env.Cache,
            env.Audit,
            NullLogger<TimeZoneSettingsService>.Instance);
        await service.UpdateAsync("Asia/Omsk", "admin");

        var controller = new InternalTelegramConfigController(env.Cache);
        var result = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(controller.GetConfig());
        var dto = Assert.IsType<TelegramBotConfigDto>(result.Value);
        Assert.Equal("Asia/Omsk", dto.TimeZone);
    }
}
