using Microsoft.Extensions.Configuration;
using UnderMineApi.Services;
using Xunit;

namespace UnderMineApi.Tests;

public sealed class ApplicationAnnouncementSchedulerTests
{
    [Fact]
    public void ShouldProcessTick_RequiresTelegramNotificationsAndWorkerEnabled()
    {
        Assert.True(ApplicationAnnouncementSchedulerService.ShouldProcessTick(
            Configuration(
                ("TelegramBot:Enabled", "true"),
                ("TelegramBot:NotificationsEnabled", "true"),
                ("Build:WorkerEnabled", "true"))));

        Assert.False(ApplicationAnnouncementSchedulerService.ShouldProcessTick(
            Configuration(
                ("TelegramBot:Enabled", "false"),
                ("TelegramBot:NotificationsEnabled", "true"),
                ("Build:WorkerEnabled", "true"))));
        Assert.False(ApplicationAnnouncementSchedulerService.ShouldProcessTick(
            Configuration(
                ("TelegramBot:Enabled", "true"),
                ("TelegramBot:NotificationsEnabled", "false"),
                ("Build:WorkerEnabled", "true"))));
        Assert.False(ApplicationAnnouncementSchedulerService.ShouldProcessTick(
            Configuration(
                ("TelegramBot:Enabled", "true"),
                ("TelegramBot:NotificationsEnabled", "true"),
                ("Build:WorkerEnabled", "false"))));
    }

    private static IConfiguration Configuration(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(pair =>
                new KeyValuePair<string, string?>(pair.Key, pair.Value)))
            .Build();
}
