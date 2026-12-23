using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using UnderMineApi.Controllers;
using UnderMineApi.DTOs;
using UnderMineApi.Middleware;
using UnderMineApi.Models;
using UnderMineApi.Services;
using UnderMineApi.Services.Security;
using Xunit;

namespace UnderMineApi.Tests;

public sealed class CaptchaSettingsTests
{
    private const long ChatOne = -1002472898790;
    private const long ChatTwo = -1002319978148;

    private static CaptchaSettingsService CreateService(
        ApplicationTestEnvironment env,
        IDictionary<string, string?>? configValues = null)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(configValues ?? new Dictionary<string, string?>())
            .Build();
        return new CaptchaSettingsService(
            env.Context,
            config,
            env.Audit,
            NullLogger<CaptchaSettingsService>.Instance);
    }

    [Fact]
    public async Task GetAsync_FallsBackToVaultEnvironmentValues()
    {
        using var env = new ApplicationTestEnvironment();
        var service = CreateService(env, new Dictionary<string, string?>
        {
            ["CAPTCHA_ENABLED"] = "true",
            ["CAPTCHA_PROTECTED_CHAT_IDS"] = $"{ChatOne}, {ChatTwo},{ChatOne}",
            ["CAPTCHA_TIMEOUT_SEC"] = "120",
            ["CAPTCHA_MAX_ATTEMPTS"] = "3",
            ["CAPTCHA_OPTIONS_COUNT"] = "4"
        });

        var settings = await service.GetAsync();

        Assert.True(settings.Enabled);
        Assert.Equal(new[] { ChatOne, ChatTwo }, settings.ProtectedChatIds);
        Assert.Equal(120, settings.TimeoutSec);
        Assert.Equal(3, settings.MaxAttempts);
        Assert.Equal(4, settings.OptionsCount);
    }

    [Fact]
    public async Task UpdateAsync_PersistsSettingsAuditsAndOverridesEnvironment()
    {
        using var env = new ApplicationTestEnvironment();
        var service = CreateService(env, new Dictionary<string, string?>
        {
            ["CAPTCHA_ENABLED"] = "false",
            ["CAPTCHA_PROTECTED_CHAT_IDS"] = ""
        });

        var updated = await service.UpdateAsync(new CaptchaSettingsUpdateDto
        {
            Enabled = true,
            ProtectedChatIds = new List<long> { ChatOne, ChatOne, ChatTwo },
            TimeoutSec = 240,
            MaxAttempts = 4,
            OptionsCount = 5
        }, "web_admin");

        Assert.True(updated.Enabled);
        Assert.Equal(new[] { ChatOne, ChatTwo }, updated.ProtectedChatIds);
        Assert.Equal(240, updated.TimeoutSec);
        Assert.Equal(4, updated.MaxAttempts);
        Assert.Equal(5, updated.OptionsCount);

        var rows = await env.Context.GlobalSettings
            .AsNoTracking()
            .Where(setting => setting.Key.StartsWith("Captcha"))
            .ToDictionaryAsync(setting => setting.Key, setting => setting.Value);
        Assert.Equal("true", rows[CaptchaSettingsDefaults.EnabledSettingKey]);
        Assert.Equal($"[{ChatOne},{ChatTwo}]", rows[CaptchaSettingsDefaults.ProtectedChatIdsSettingKey]);
        Assert.Equal("240", rows[CaptchaSettingsDefaults.TimeoutSecondsSettingKey]);
        Assert.Equal("4", rows[CaptchaSettingsDefaults.MaxAttemptsSettingKey]);
        Assert.Equal("5", rows[CaptchaSettingsDefaults.OptionsCountSettingKey]);

        var audit = await env.Context.AdminAudits.AsNoTracking().SingleAsync();
        Assert.Equal("web_admin", audit.Actor);
        Assert.Equal("update_captcha_settings", audit.Action);
        Assert.Equal("global_settings", audit.TargetType);
        Assert.Contains("enabled=true", audit.Details);
        Assert.Contains("protectedChats=2", audit.Details);

        env.Context.ChangeTracker.Clear();
        var current = await service.GetAsync();
        Assert.True(current.Enabled);
        Assert.Equal(new[] { ChatOne, ChatTwo }, current.ProtectedChatIds);

        var disabled = await service.UpdateAsync(new CaptchaSettingsUpdateDto
        {
            Enabled = false,
            ProtectedChatIds = new List<long>(),
            TimeoutSec = 60,
            MaxAttempts = 1,
            OptionsCount = 2
        }, "web_admin");
        Assert.False(disabled.Enabled);
        Assert.Empty(disabled.ProtectedChatIds);
    }

    [Fact]
    public async Task UpdateAsync_RejectsInvalidSettings()
    {
        using var env = new ApplicationTestEnvironment();
        var service = CreateService(env);

        var noChats = await Assert.ThrowsAsync<CaptchaSettingsException>(() =>
            service.UpdateAsync(new CaptchaSettingsUpdateDto
            {
                Enabled = true,
                ProtectedChatIds = new List<long>(),
                TimeoutSec = 180,
                MaxAttempts = 2,
                OptionsCount = 6
            }, "admin"));
        Assert.Equal("PROTECTED_CHATS_REQUIRED", noChats.ErrorCode);

        var zeroChat = await Assert.ThrowsAsync<CaptchaSettingsException>(() =>
            service.UpdateAsync(new CaptchaSettingsUpdateDto
            {
                Enabled = false,
                ProtectedChatIds = new List<long> { 0 },
                TimeoutSec = 180,
                MaxAttempts = 2,
                OptionsCount = 6
            }, "admin"));
        Assert.Equal("INVALID_CHAT_ID", zeroChat.ErrorCode);

        var badTimeout = await Assert.ThrowsAsync<CaptchaSettingsException>(() =>
            service.UpdateAsync(new CaptchaSettingsUpdateDto
            {
                Enabled = false,
                ProtectedChatIds = new List<long> { ChatOne },
                TimeoutSec = 1,
                MaxAttempts = 2,
                OptionsCount = 6
            }, "admin"));
        Assert.Equal("INVALID_TIMEOUT", badTimeout.ErrorCode);

        var badAttempts = await Assert.ThrowsAsync<CaptchaSettingsException>(() =>
            service.UpdateAsync(new CaptchaSettingsUpdateDto
            {
                Enabled = false,
                ProtectedChatIds = new List<long> { ChatOne },
                TimeoutSec = 180,
                MaxAttempts = 20,
                OptionsCount = 6
            }, "admin"));
        Assert.Equal("INVALID_MAX_ATTEMPTS", badAttempts.ErrorCode);

        var badOptions = await Assert.ThrowsAsync<CaptchaSettingsException>(() =>
            service.UpdateAsync(new CaptchaSettingsUpdateDto
            {
                Enabled = false,
                ProtectedChatIds = new List<long> { ChatOne },
                TimeoutSec = 180,
                MaxAttempts = 2,
                OptionsCount = 11
            }, "admin"));
        Assert.Equal("INVALID_OPTIONS_COUNT", badOptions.ErrorCode);
    }

    [Fact]
    public async Task Controllers_ExposeValidatedSettingsAndExpectedPolicies()
    {
        using var env = new ApplicationTestEnvironment();
        var service = CreateService(env);
        var admin = new AdminCaptchaController(service)
        {
            ControllerContext = ApplicationTestEnvironment.ControllerContextFor("web_admin", "admin")
        };

        var get = Assert.IsType<OkObjectResult>(await admin.GetSettings());
        var current = Assert.IsType<CaptchaSettingsDto>(get.Value);
        Assert.False(current.Enabled);

        var put = Assert.IsType<OkObjectResult>(await admin.UpdateSettings(new CaptchaSettingsUpdateDto
        {
            Enabled = true,
            ProtectedChatIds = new List<long> { ChatOne },
            TimeoutSec = 180,
            MaxAttempts = 2,
            OptionsCount = 6
        }));
        Assert.True(Assert.IsType<CaptchaSettingsDto>(put.Value).Enabled);

        var bad = await admin.UpdateSettings(new CaptchaSettingsUpdateDto
        {
            Enabled = true,
            ProtectedChatIds = new List<long>(),
            TimeoutSec = 180,
            MaxAttempts = 2,
            OptionsCount = 6
        });
        var badResult = Assert.IsType<BadRequestObjectResult>(bad);
        var payload = JsonSerializer.SerializeToElement(
            badResult.Value,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal("PROTECTED_CHATS_REQUIRED", payload.GetProperty("error").GetString());

        var internalController = new InternalTelegramCaptchaController(service);
        var internalResult = Assert.IsType<OkObjectResult>(await internalController.GetSettings());
        var internalDto = Assert.IsType<CaptchaSettingsDto>(internalResult.Value);
        Assert.True(internalDto.Enabled);
        Assert.Equal(new[] { ChatOne }, internalDto.ProtectedChatIds);

        var getPolicy = typeof(AdminCaptchaController)
            .GetMethod(nameof(AdminCaptchaController.GetSettings))!
            .GetCustomAttribute<AuthorizeAttribute>();
        Assert.Equal(Permissions.AdminAreaPolicy, getPolicy?.Policy);
        var putPolicy = typeof(AdminCaptchaController)
            .GetMethod(nameof(AdminCaptchaController.UpdateSettings))!
            .GetCustomAttribute<AuthorizeAttribute>();
        Assert.Equal(Permissions.SettingsManagePolicy, putPolicy?.Policy);
    }

    [Fact]
    public async Task ApiLockMiddleware_AllowsCaptchaSettingsPolling()
    {
        using var env = new ApplicationTestEnvironment();
        env.Cache.IsApiLocked = true;
        var nextCalled = false;
        var middleware = new ApiLockMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        }, NullLogger<ApiLockMiddleware>.Instance);
        var http = new DefaultHttpContext();
        http.Request.Path = "/api/internal/v1/telegram/captcha/settings";

        await middleware.InvokeAsync(http, env.Cache);

        Assert.True(nextCalled);
        Assert.NotEqual(StatusCodes.Status503ServiceUnavailable, http.Response.StatusCode);
    }
}
