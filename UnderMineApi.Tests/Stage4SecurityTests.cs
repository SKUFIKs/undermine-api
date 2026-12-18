using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UnderMineApi.Controllers;
using UnderMineApi.DTOs;
using UnderMineApi.Middleware;
using UnderMineApi.Options;
using UnderMineApi.Services;
using UnderMineApi.Services.Security;
using Xunit;

namespace UnderMineApi.Tests;

public class Stage4SecurityTests
{
    [Fact]
    public async Task ApiLockMiddleware_RouteMatrix_EnforcesExactInternalAllowList()
    {
        using var env = new AdminTestEnvironment();
        env.Cache.IsApiLocked = true;
        var captured = new CapturingLogger<ApiLockMiddleware>();
        var nextCalled = 0;

        var middleware = new ApiLockMiddleware(
            async context =>
            {
                nextCalled++;
                await Task.CompletedTask;
            },
            captured);

        async Task<(int Next, int Status, string Body)> Invoke(
            string path,
            string method = "GET",
            ClaimsPrincipal? user = null,
            bool supportAllow = false,
            string? query = null)
        {
            env.Cache.SupportAllowDuringMaintenance = supportAllow;
            nextCalled = 0;
            var context = new DefaultHttpContext();
            context.Request.Path = path;
            context.Request.Method = method;
            if (query != null)
                context.Request.QueryString = new QueryString(query);
            context.User = user ?? new ClaimsPrincipal(new ClaimsIdentity());
            context.Response.Body = new MemoryStream();
            await middleware.InvokeAsync(context, env.Cache);
            context.Response.Body.Position = 0;
            var body = await new StreamReader(context.Response.Body).ReadToEndAsync();
            return (nextCalled, context.Response.StatusCode, body);
        }

        // Exact worker lease/ack routes are always allowed while maintenance is on.
        foreach (var path in new[]
        {
            "/api/internal/v1/telegram/notifications/lease",
            "/api/internal/v1/telegram/notifications/ack"
        })
        {
            var result = await Invoke(path, "POST");
            Assert.Equal(1, result.Next);
        }

        // Admin maintenance and /admin/me reach the controller (controller enforces admin role).
        foreach (var path in new[]
        {
            "/api/internal/v1/telegram/admin/me",
            "/api/internal/v1/telegram/admin/maintenance"
        })
        {
            var result = await Invoke(path, "POST", query: "?actorTelegramId=1001");
            Assert.Equal(1, result.Next);
        }

        var commandAccess = await Invoke(
            "/api/internal/v1/telegram/commands/access", "GET", query: "?telegramId=1001");
        Assert.Equal(1, commandAccess.Next);
        var chatSync = await Invoke("/api/internal/v1/telegram/chats/sync", "POST");
        Assert.Equal(1, chatSync.Next);

        // All /support/* routes are allowed only when SupportAllowDuringMaintenance is true.
        var supportRoutes = new[]
        {
            ("GET", "/api/internal/v1/telegram/support/status"),
            ("POST", "/api/internal/v1/telegram/support/tickets"),
            ("PATCH", "/api/internal/v1/telegram/support/tickets/42/group-message"),
            ("POST", "/api/internal/v1/telegram/support/tickets/42/user-message"),
            ("GET", "/api/internal/v1/telegram/support/tickets/42"),
            ("POST", "/api/internal/v1/telegram/support/tickets/42/admin-reply"),
            ("POST", "/api/internal/v1/telegram/support/tickets/42/close"),
            ("PATCH", "/api/internal/v1/telegram/support/tickets/42/messages/9/delivery")
        };
        foreach (var (method, path) in supportRoutes)
        {
            var allowed = await Invoke(path, method, supportAllow: true);
            Assert.Equal(1, allowed.Next);
            var blocked = await Invoke(path, method, supportAllow: false);
            Assert.Equal(0, blocked.Next);
            Assert.Equal(503, blocked.Status);
        }

        // Everything else under /api/internal/v1/telegram/* is rejected with 503 MAINTENANCE.
        var blockedRoutes = new[]
        {
            ("GET", "/api/internal/v1/telegram/admin/reports"),
            ("GET", "/api/internal/v1/telegram/admin/reports/42"),
            ("PATCH", "/api/internal/v1/telegram/admin/reports/42"),
            ("GET", "/api/internal/v1/telegram/admin/users/search"),
            ("GET", "/api/internal/v1/telegram/admin/users/42"),
            ("POST", "/api/internal/v1/telegram/admin/users/42/ban"),
            ("POST", "/api/internal/v1/telegram/admin/users/42/unban"),
            ("GET", "/api/internal/v1/telegram/admin/chat"),
            ("GET", "/api/internal/v1/telegram/admin/downloads"),
            ("POST", "/api/internal/v1/telegram/admin/downloads/toggle"),
            ("POST", "/api/internal/v1/telegram/issue-code"),
            ("GET", "/api/internal/v1/telegram/users/777"),
            ("POST", "/api/internal/v1/telegram/users/777/unlink"),
            ("GET", "/api/internal/v1/telegram/users/777/notifications"),
            ("PATCH", "/api/internal/v1/telegram/users/777/notifications"),
            ("GET", "/api/internal/v1/telegram/servers"),
            ("GET", "/api/internal/v1/telegram/commands/access/extra"),
            ("GET", "/api/internal/v1/telegram/downloads"),
            ("POST", "/api/internal/v1/telegram/notifications/lease/extra"),
            ("POST", "/api/internal/v1/telegram/notifications/ack/"),
            ("GET", "/api/internal/v1/telegram/admin/me/"),
            ("GET", "/api/internal/v1/telegram/admin/me/extra"),
            ("GET", "/api/internal/v1/telegram/admin/maintenance/extra"),
            ("GET", "/api/internal/v1/telegram/supporting/status")
        };
        foreach (var (method, path) in blockedRoutes)
        {
            var result = await Invoke(path, method, supportAllow: true);
            Assert.Equal(0, result.Next);
            Assert.Equal(503, result.Status);
            using var doc = JsonDocument.Parse(result.Body);
            Assert.Equal("MAINTENANCE", doc.RootElement.GetProperty("error").GetString());
        }

        // An authenticated admin JWT must not open non-allowlisted internal routes.
        var admin = AdminPrincipal();
        foreach (var (method, path) in new[]
        {
            ("GET", "/api/internal/v1/telegram/admin/reports"),
            ("GET", "/api/internal/v1/telegram/admin/users/search"),
            ("GET", "/api/internal/v1/telegram/admin/chat"),
            ("GET", "/api/internal/v1/telegram/servers")
        })
        {
            var result = await Invoke(path, method, admin, supportAllow: false);
            Assert.Equal(0, result.Next);
            Assert.Equal(503, result.Status);
        }

        // Authenticated admins still bypass the lock for non-internal admin/public API routes.
        var publicAdmin = await Invoke("/api/v1.0/admin/downloads", "POST", admin);
        Assert.Equal(1, publicAdmin.Next);
        var publicAnonymous = await Invoke("/api/v1.0/servers", "GET");
        Assert.Equal(0, publicAnonymous.Next);
        Assert.Equal(503, publicAnonymous.Status);

        // Health and non-API paths are outside the lock scope.
        var health = await Invoke("/health/ready", "GET");
        Assert.Equal(1, health.Next);
        var outside = await Invoke("/admin/index.html", "GET");
        Assert.Equal(1, outside.Next);
    }

    [Fact]
    public async Task ApiLockMiddleware_MaintenanceCanBeDisabledThroughAdminEndpoint()
    {
        using var env = new AdminTestEnvironment();
        await env.SeedUserAsync("admin", telegramId: 9101, role: "admin");
        await env.Maintenance.SetAsync(true, "admin", viaTelegram: false);
        Assert.True(env.Cache.IsApiLocked);
        Assert.True(await env.Maintenance.GetAsync());

        // Before switching maintenance off, regular bot admin routes are blocked.
        var blockedContext = new DefaultHttpContext();
        blockedContext.Request.Path = "/api/internal/v1/telegram/admin/reports";
        blockedContext.Request.Method = "GET";
        blockedContext.Response.Body = new MemoryStream();
        var blocked = new ApiLockMiddleware(_ => Task.CompletedTask, NullLogger<ApiLockMiddleware>.Instance);
        await blocked.InvokeAsync(blockedContext, env.Cache);
        Assert.Equal(503, blockedContext.Response.StatusCode);

        // The dedicated maintenance endpoint is allowed through and actually disables the lock.
        var toggleContext = new DefaultHttpContext();
        toggleContext.Request.Path = "/api/internal/v1/telegram/admin/maintenance";
        toggleContext.Request.Method = "POST";
        toggleContext.Response.Body = new MemoryStream();
        IActionResult? toggleResult = null;
        var toggleMiddleware = new ApiLockMiddleware(
            async context =>
            {
                toggleResult = await env.Controller.SetMaintenance(
                    new TelegramAdminMaintenanceRequestDto
                    {
                        ActorTelegramId = 9101,
                        Enabled = false
                    },
                    CancellationToken.None);
                context.Response.StatusCode = (toggleResult as ObjectResult)?.StatusCode ?? 200;
            },
            NullLogger<ApiLockMiddleware>.Instance);
        await toggleMiddleware.InvokeAsync(toggleContext, env.Cache);

        Assert.IsType<OkObjectResult>(toggleResult);
        Assert.Equal(200, toggleContext.Response.StatusCode);
        Assert.False(env.Cache.IsApiLocked);
        Assert.False(await env.Maintenance.GetAsync());

        // After the toggle, the previously blocked endpoint is allowed through.
        var nextCalled = 0;
        var after = new ApiLockMiddleware(
            _ =>
            {
                nextCalled++;
                return Task.CompletedTask;
            },
            NullLogger<ApiLockMiddleware>.Instance);
        var allowedContext = new DefaultHttpContext();
        allowedContext.Request.Path = "/api/internal/v1/telegram/admin/reports";
        allowedContext.Request.Method = "GET";
        allowedContext.Response.Body = new MemoryStream();
        await after.InvokeAsync(allowedContext, env.Cache);
        Assert.Equal(1, nextCalled);
    }

    [Fact]
    public async Task ApiLockMiddleware_DuringMaintenance_AdminMeAndMaintenanceControllersEnforceRole()
    {
        using var env = new AdminTestEnvironment();
        await env.SeedUserAsync("admin", telegramId: 9201, role: "admin");
        await env.SeedUserAsync("mod", telegramId: 9202, role: "moderator");
        await env.SeedUserAsync("plain", telegramId: 9203, role: "user");
        env.Permissions.Grant("moderator", Permissions.ReportsView);
        await env.Maintenance.SetAsync(true, "admin", viaTelegram: false);
        Assert.True(env.Cache.IsApiLocked);

        // /admin/me: admin allowed, moderator 503 MAINTENANCE, plain has no admin permission -> 403.
        var adminMe = await env.Controller.GetMe(9201, CancellationToken.None);
        var adminMePayload = Assert.IsType<TelegramAdminMeDto>(Assert.IsType<OkObjectResult>(adminMe).Value);
        Assert.True(adminMePayload.MaintenanceEnabled);

        var modMe = await env.Controller.GetMe(9202, CancellationToken.None);
        var modObject = Assert.IsType<ObjectResult>(modMe);
        Assert.Equal(503, modObject.StatusCode);
        var modJson = JsonSerializer.SerializeToElement(modObject.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal("MAINTENANCE", modJson.GetProperty("error").GetString());

        var plainMe = await env.Controller.GetMe(9203, CancellationToken.None);
        Assert.Equal(403, Assert.IsType<ObjectResult>(plainMe).StatusCode);

        // /admin/maintenance: admin 200, moderator/plain 403.
        var adminMaint = await env.Controller.GetMaintenance(9201, CancellationToken.None);
        Assert.IsType<OkObjectResult>(adminMaint);
        var modMaint = await env.Controller.GetMaintenance(9202, CancellationToken.None);
        Assert.Equal(403, Assert.IsType<ObjectResult>(modMaint).StatusCode);
        var plainMaint = await env.Controller.GetMaintenance(9203, CancellationToken.None);
        Assert.Equal(403, Assert.IsType<ObjectResult>(plainMaint).StatusCode);
    }

    [Fact]
    public async Task LoggingMiddleware_AuthFilterAndLockDoNotLogSecrets()
    {
        var requestLogs = new CapturingLogger<RequestLoggingMiddleware>();
        var requestMiddleware = new RequestLoggingMiddleware(
            _ => Task.CompletedTask,
            requestLogs);
        var requestContext = new DefaultHttpContext();
        requestContext.Request.Path = "/api/internal/v1/telegram/admin/users/search";
        requestContext.Request.QueryString = new QueryString("?query=SECRET_QUERY_VALUE");
        requestContext.Request.Headers["X-Internal-Token"] = "SECRET_HEADER_TOKEN_123";
        requestContext.Request.Headers.UserAgent = "TestAgent/1.0";
        requestContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("SECRET_REQUEST_BODY_789"));
        requestContext.Response.Body = new MemoryStream();

        await requestMiddleware.InvokeAsync(requestContext);
        var requestOutput = string.Join("\n", requestLogs.Entries);
        Assert.Contains("/api/internal/v1/telegram/admin/users/search", requestOutput);
        Assert.DoesNotContain("SECRET_QUERY_VALUE", requestOutput);
        Assert.DoesNotContain("SECRET_HEADER_TOKEN_123", requestOutput);
        Assert.DoesNotContain("SECRET_REQUEST_BODY_789", requestOutput);

        var authLogs = new CapturingLogger<InternalBotAuthFilter>();
        var authOptions = new TelegramBotOptions
        {
            Enabled = true,
            InternalToken = "EXPECTED_TOKEN_0123456789012345678901"
        };
        var authFilter = new InternalBotAuthFilter(Microsoft.Extensions.Options.Options.Create(authOptions), authLogs);
        var authHttpContext = new DefaultHttpContext();
        authHttpContext.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("203.0.113.42");
        authHttpContext.Request.Headers[InternalBotAuthFilter.HeaderName] = "WRONG_PROVIDED_TOKEN_987";
        var actionContext = new Microsoft.AspNetCore.Mvc.ActionContext(
            authHttpContext,
            new Microsoft.AspNetCore.Routing.RouteData(),
            new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor(),
            new Microsoft.AspNetCore.Mvc.ModelBinding.ModelStateDictionary());
        var authContext = new Microsoft.AspNetCore.Mvc.Filters.AuthorizationFilterContext(
            actionContext, new List<Microsoft.AspNetCore.Mvc.Filters.IFilterMetadata>());
        await authFilter.OnAuthorizationAsync(authContext);
        var authOutput = string.Join("\n", authLogs.Entries);
        Assert.Contains("invalid X-Internal-Token", authOutput);
        Assert.DoesNotContain("WRONG_PROVIDED_TOKEN_987", authOutput);
        Assert.DoesNotContain("EXPECTED_TOKEN_0123456789012345678901", authOutput);
        var unauthorized = Assert.IsType<ObjectResult>(authContext.Result);
        Assert.Equal(401, unauthorized.StatusCode);

        var lockLogs = new CapturingLogger<ApiLockMiddleware>();
        var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var cache = new ConfigCacheService(
            services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ConfigCacheService>.Instance)
        {
            IsApiLocked = true,
            SupportAllowDuringMaintenance = false
        };
        var lockMiddleware = new ApiLockMiddleware(_ => Task.CompletedTask, lockLogs);
        var lockContext = new DefaultHttpContext();
        lockContext.Request.Path = "/api/internal/v1/telegram/admin/reports";
        lockContext.Request.Method = "POST";
        lockContext.Request.QueryString = new QueryString("?token=SECRET_LOCK_QUERY");
        lockContext.Request.Headers["X-Internal-Token"] = "SECRET_LOCK_HEADER";
        lockContext.Response.Body = new MemoryStream();
        await lockMiddleware.InvokeAsync(lockContext, cache);
        var lockOutput = string.Join("\n", lockLogs.Entries);
        Assert.Contains("/api/internal/v1/telegram/admin/reports", lockOutput);
        Assert.DoesNotContain("SECRET_LOCK_QUERY", lockOutput);
        Assert.DoesNotContain("SECRET_LOCK_HEADER", lockOutput);
        Assert.Equal(503, lockContext.Response.StatusCode);
    }

    private static ClaimsPrincipal AdminPrincipal()
    {
        var identity = new ClaimsIdentity(
            new[]
            {
                new Claim(ClaimTypes.Name, "admin"),
                new Claim(ClaimTypes.Role, "admin")
            },
            "test");
        return new ClaimsPrincipal(identity);
    }
}
