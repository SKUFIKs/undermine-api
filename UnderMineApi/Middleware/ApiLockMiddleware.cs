using UnderMineApi.Services;

namespace UnderMineApi.Middleware
{
    public class ApiLockMiddleware
    {
        private readonly RequestDelegate _next;
        private readonly ILogger<ApiLockMiddleware> _logger;

        public ApiLockMiddleware(RequestDelegate next, ILogger<ApiLockMiddleware> logger)
        {
            _next = next;
            _logger = logger;
        }

        public async Task InvokeAsync(HttpContext context, ConfigCacheService cache)
        {
            // Maintenance mode only locks the API surface: health checks, the admin panel
            // static files and anything else outside /api must stay reachable.
            var isApiRequest = context.Request.Path.StartsWithSegments("/api");

            if (!cache.IsApiLocked || !isApiRequest)
            {
                await _next(context);
                return;
            }

            // The game server keeps running during maintenance; its token-protected chat
            // ingest endpoint must stay reachable so history does not develop a gap.
            if (context.Request.Path.StartsWithSegments("/api/v1.0/server-chat"))
            {
                await _next(context);
                return;
            }

            // Support intake can stay reachable during maintenance when the global switch is on.
            if (context.Request.Path.StartsWithSegments("/api/internal/v1/telegram/support") &&
                cache.SupportAllowDuringMaintenance)
            {
                await _next(context);
                return;
            }

            // The notification worker must keep draining server/build alerts during maintenance.
            var requestPath = context.Request.Path.Value;
            if (string.Equals(requestPath, "/api/internal/v1/telegram/notifications/lease", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(requestPath, "/api/internal/v1/telegram/notifications/ack", StringComparison.OrdinalIgnoreCase))
            {
                await _next(context);
                return;
            }

            // Admins must be able to open the bot admin menu and switch maintenance off while
            // the public API is locked. Non-admin access to /admin/me is rejected by the controller.
            if (string.Equals(requestPath, "/api/internal/v1/telegram/admin/me", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(requestPath, "/api/internal/v1/telegram/admin/maintenance", StringComparison.OrdinalIgnoreCase))
            {
                await _next(context);
                return;
            }

            // Command availability lookup is read-only and must keep working while the bot
            // admin/support flows are allowed during maintenance.
            if (string.Equals(requestPath, "/api/internal/v1/telegram/commands/access", StringComparison.OrdinalIgnoreCase))
            {
                await _next(context);
                return;
            }

            // The bot reads the configured display time zone from this endpoint on startup
            // and periodically; it is read-only metadata and must remain reachable.
            if (string.Equals(requestPath, "/api/internal/v1/telegram/config", StringComparison.OrdinalIgnoreCase))
            {
                await _next(context);
                return;
            }

            // The bot polls runtime captcha settings so admin changes apply without redeploying.
            if (string.Equals(
                    requestPath,
                    "/api/internal/v1/telegram/captcha/settings",
                    StringComparison.OrdinalIgnoreCase))
            {
                await _next(context);
                return;
            }

            // The bot refreshes its command menu from this read-only availability snapshot
            // even while the public API is under maintenance.
            if (string.Equals(
                    requestPath,
                    "/api/internal/v1/telegram/applications/availability",
                    StringComparison.OrdinalIgnoreCase))
            {
                await _next(context);
                return;
            }

            // Chat membership sync is metadata-only and may happen whenever the bot is added
            // or removed from a group/channel, including while the public API is in maintenance.
            if (string.Equals(requestPath, "/api/internal/v1/telegram/chats/sync", StringComparison.OrdinalIgnoreCase))
            {
                await _next(context);
                return;
            }

            // Authenticated admins bypass the lock for the admin panel and public API routes.
            // Internal bot routes stay strictly behind the explicit allow-list above even when
            // the caller happens to carry an admin JWT.
            if (!context.Request.Path.StartsWithSegments("/api/internal") &&
                context.User?.Identity?.IsAuthenticated == true &&
                context.User.IsInRole("admin"))
            {
                await _next(context);
                return;
            }

            context.Response.StatusCode = 503;
            var requestId = LogSanitizer.Clean(context.Items.ContainsKey("RequestId")
                ? context.Items["RequestId"]?.ToString()
                : Guid.NewGuid().ToString());

            var method = LogSanitizer.Clean(context.Request.Method);
            var path = LogSanitizer.Clean(context.Request.Path.ToString());
            var clientIp = LogSanitizer.Clean(context.Connection.RemoteIpAddress?.ToString() ?? "unknown");

            using (_logger.BeginScope(new Dictionary<string, object?>
            {
                ["RequestId"] = requestId,
                ["Method"] = method,
                ["Path"] = path,
                ["ClientIP"] = clientIp
            }))
            {
                _logger.LogWarning(
                    "Request rejected: API is in maintenance mode. {Method} {Path} [RequestId: {RequestId}] [ClientIP: {ClientIP}]",
                    method,
                    path,
                    requestId,
                    clientIp);
            }

            await context.Response.WriteAsJsonAsync(new
            {
                status = StatusCodes.Status503ServiceUnavailable,
                error = "MAINTENANCE",
                message = "Server is under maintenance. Please try again later.",
                request_id = requestId
            });
        }
    }
}
