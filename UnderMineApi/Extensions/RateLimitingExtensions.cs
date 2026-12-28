using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using UnderMineApi.Services.Registration;

namespace UnderMineApi.Extensions;

/// <summary>
/// Rate limiting policies separated by workload:
/// <list type="bullet">
///   <item><c>api</c> — normal client traffic (public/user endpoints);</item>
///   <item><c>admin</c> — admin panel, which polls builds/logs;</item>
///   <item><c>auth</c> — login / token validation (strict, per subnet);</item>
///   <item><c>register</c> — account creation (very strict, per subnet);</item>
/// </list>
/// Authenticated requests are partitioned by user id, so several administrators behind one NAT
/// do not share a single budget. Anonymous requests fall back to the normalized IP/subnet key.
/// </summary>
public static class RateLimitingExtensions
{
    public const string ApiPolicy = "api";
    public const string AdminPolicy = "admin";
    public const string AuthPolicy = "auth";
    public const string RegisterPolicy = "register";
    public const string ReportsPolicy = "reports";
    public const string InternalBotPolicy = "internal-bot";
    public const string ServerChatPolicy = "server-chat";
    public const string PlayerStatsPolicy = "player-stats";
    public const string ServerAuthKeyRegistrationPolicy = "server-auth-key-registration";
    public const string ServerAssertionPolicy = "server-assertion";
    public const string ServerProofValidationPolicy = "server-proof-validation";

    public static IServiceCollection AddConfiguredRateLimiting(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var apiPermit = Math.Max(1, configuration.GetValue("RateLimiting:Api:PermitLimit", 120));
        var apiWindow = Seconds(configuration.GetValue("RateLimiting:Api:WindowSeconds", 60));

        var adminPermit = Math.Max(1, configuration.GetValue("RateLimiting:Admin:PermitLimit", 600));
        var adminWindow = Seconds(configuration.GetValue("RateLimiting:Admin:WindowSeconds", 60));

        var authPermit = Math.Max(1, configuration.GetValue("RateLimiting:Auth:PermitLimit", 20));
        var authWindow = Seconds(configuration.GetValue("RateLimiting:Auth:WindowSeconds", 60));

        // Backwards-compatible with the values shipped together with API-03.
        var registerPermit = Math.Max(1, configuration.GetValue(
            "RateLimiting:Register:PermitLimit",
            configuration.GetValue("Registration:RateLimitPermits", 10)));
        var registerWindow = Seconds(configuration.GetValue(
            "RateLimiting:Register:WindowSeconds",
            configuration.GetValue("Registration:RateLimitWindowMinutes", 10) * 60));

        var staticPermit = Math.Max(1, configuration.GetValue("RateLimiting:Static:PermitLimit", 1000));
        var staticWindow = Seconds(configuration.GetValue("RateLimiting:Static:WindowSeconds", 10));

        // Crash-report uploads are rare but can carry up to 30 MB. Keep the anonymous budget
        // small; authenticated users get their own bucket through the user-id partition.
        var reportsPermit = Math.Max(1, configuration.GetValue("RateLimiting:Reports:PermitLimit", 10));
        var reportsWindow = Seconds(configuration.GetValue("RateLimiting:Reports:WindowSeconds", 600));

        // The bot is a single internal caller; keep its budget separate from anonymous API
        // traffic and do not partition it by the bot container IP.
        var internalBotPermit = Math.Max(1, configuration.GetValue("RateLimiting:InternalBot:PermitLimit", 600));
        var internalBotWindow = Seconds(configuration.GetValue("RateLimiting:InternalBot:WindowSeconds", 60));

        var serverChatPermit = Math.Max(1, configuration.GetValue("RateLimiting:ServerChat:PermitLimit", 3000));
        var serverChatWindow = Seconds(configuration.GetValue("RateLimiting:ServerChat:WindowSeconds", 60));

        var playerStatsPermit = Math.Max(1, configuration.GetValue("RateLimiting:PlayerStats:PermitLimit", 6000));
        var playerStatsWindow = Seconds(configuration.GetValue("RateLimiting:PlayerStats:WindowSeconds", 60));

        var serverAuthKeyRegistrationPermit = Math.Max(1,
            configuration.GetValue("RateLimiting:ServerAuthKeyRegistration:PermitLimit", 30));
        var serverAuthKeyRegistrationWindow = Seconds(
            configuration.GetValue("RateLimiting:ServerAuthKeyRegistration:WindowSeconds", 60));

        var serverAssertionPermit = Math.Max(1, configuration.GetValue("RateLimiting:ServerAssertions:PermitLimit", 30));
        var serverAssertionWindow = Seconds(configuration.GetValue("RateLimiting:ServerAssertions:WindowSeconds", 60));

        var serverProofValidationPermit = Math.Max(1, configuration.GetValue("RateLimiting:ServerProofValidation:PermitLimit", 1200));
        var serverProofValidationWindow = Seconds(configuration.GetValue("RateLimiting:ServerProofValidation:WindowSeconds", 60));

        // A request with an invalid shared token must never be able to exhaust the single
        // internal caller budget. Valid callers share one bucket; everyone else is partitioned
        // by source IP until the authorization filter rejects the request.
        var internalBotToken = configuration["TelegramBot:InternalToken"] ?? string.Empty;
        var serverChatToken = configuration["ServerChat:InternalToken"] ?? string.Empty;
        var playerStatsToken = configuration["PlayerStats:InternalToken"] ?? string.Empty;
        if (playerStatsToken.Trim().Length < 32)
            playerStatsToken = string.Empty;
        var serverAuthKeyRegistrationToken = configuration["ServerAuth:KeyRegistrationToken"] ?? string.Empty;
        if (string.IsNullOrWhiteSpace(serverAuthKeyRegistrationToken))
            serverAuthKeyRegistrationToken = serverChatToken;
        if (serverAuthKeyRegistrationToken.Trim().Length < 32)
            serverAuthKeyRegistrationToken = string.Empty;

        var ipv4Prefix = Math.Clamp(configuration.GetValue("Registration:Ipv4PrefixLength", 32), 1, 32);
        var ipv6Prefix = Math.Clamp(configuration.GetValue("Registration:Ipv6PrefixLength", 64), 1, 128);

        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
            {
                // The global limiter is applied to every request, including endpoints that
                // declare their own [EnableRateLimiting] policy. Let those endpoints be handled
                // by their named policy only (otherwise the global API window becomes a hard cap
                // for the admin/auth/register budgets as well).
                var explicitPolicy = httpContext.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>();
                if (explicitPolicy != null)
                    return RateLimitPartition.GetNoLimiter<string>("policy:" + explicitPolicy.PolicyName);

                // Static assets (admin SPA, health) are outside the API budget.
                if (!httpContext.Request.Path.StartsWithSegments("/api"))
                {
                    return RateLimitPartition.GetFixedWindowLimiter(
                        partitionKey: "static",
                        factory: _ => FixedWindow(staticPermit, staticWindow));
                }

                return RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: PartitionKey(httpContext, ipv4Prefix, ipv6Prefix, preferUser: true),
                    factory: _ => FixedWindow(apiPermit, apiWindow));
            });

            options.AddPolicy(ApiPolicy, httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: PartitionKey(httpContext, ipv4Prefix, ipv6Prefix, preferUser: true),
                    factory: _ => FixedWindow(apiPermit, apiWindow)));

            options.AddPolicy(AdminPolicy, httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: PartitionKey(httpContext, ipv4Prefix, ipv6Prefix, preferUser: true),
                    factory: _ => FixedWindow(adminPermit, adminWindow)));

            options.AddPolicy(AuthPolicy, httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: PartitionKey(httpContext, ipv4Prefix, ipv6Prefix, preferUser: false),
                    factory: _ => FixedWindow(authPermit, authWindow)));

            options.AddPolicy(RegisterPolicy, httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: PartitionKey(httpContext, ipv4Prefix, ipv6Prefix, preferUser: false),
                    factory: _ => FixedWindow(registerPermit, registerWindow)));

            options.AddPolicy(ReportsPolicy, httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: PartitionKey(httpContext, ipv4Prefix, ipv6Prefix, preferUser: true),
                    factory: _ => FixedWindow(reportsPermit, reportsWindow)));

            options.AddPolicy(InternalBotPolicy, httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: InternalPolicyPartitionKey(
                        httpContext,
                        internalBotToken,
                        "internal-bot",
                        "internal-bot-invalid",
                        ipv4Prefix,
                        ipv6Prefix),
                    factory: _ => FixedWindow(internalBotPermit, internalBotWindow)));

            options.AddPolicy(ServerChatPolicy, httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: InternalPolicyPartitionKey(
                        httpContext,
                        serverChatToken,
                        "server-chat",
                        "server-chat-invalid",
                        ipv4Prefix,
                        ipv6Prefix),
                    factory: _ => FixedWindow(serverChatPermit, serverChatWindow)));

            options.AddPolicy(PlayerStatsPolicy, httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: InternalPolicyPartitionKey(
                        httpContext,
                        playerStatsToken,
                        "player-stats",
                        "player-stats-invalid",
                        ipv4Prefix,
                        ipv6Prefix),
                    factory: _ => FixedWindow(playerStatsPermit, playerStatsWindow)));

            options.AddPolicy(ServerAuthKeyRegistrationPolicy, httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: InternalPolicyPartitionKey(
                        httpContext,
                        serverAuthKeyRegistrationToken,
                        "server-auth-key-registration",
                        "server-auth-key-registration-invalid",
                        ipv4Prefix,
                        ipv6Prefix),
                    factory: _ => FixedWindow(serverAuthKeyRegistrationPermit, serverAuthKeyRegistrationWindow)));

            options.AddPolicy(ServerAssertionPolicy, httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: PartitionKey(httpContext, ipv4Prefix, ipv6Prefix, preferUser: true),
                    factory: _ => FixedWindow(serverAssertionPermit, serverAssertionWindow)));

            options.AddPolicy(ServerProofValidationPolicy, httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: PartitionKey(httpContext, ipv4Prefix, ipv6Prefix, preferUser: false),
                    factory: _ => FixedWindow(serverProofValidationPermit, serverProofValidationWindow)));

            options.OnRejected = async (context, token) =>
            {
                var http = context.HttpContext;
                if (http.Response.HasStarted)
                    return;

                var retryAfterSeconds = 0;
                if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
                    retryAfterSeconds = (int)Math.Ceiling(retryAfter.TotalSeconds);

                if (retryAfterSeconds > 0)
                    http.Response.Headers["Retry-After"] = retryAfterSeconds.ToString(CultureInfo.InvariantCulture);

                var requestId = http.Items.TryGetValue("RequestId", out var id) ? id?.ToString() : null;

                http.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                await http.Response.WriteAsJsonAsync(new
                {
                    status = 429,
                    error = "RATE_LIMITED",
                    message = "Too many requests. Please retry later.",
                    retry_after = retryAfterSeconds > 0 ? retryAfterSeconds : (int?)null,
                    request_id = requestId
                }, token);
            };
        });

        return services;
    }

    internal static string InternalPolicyPartitionKey(
        HttpContext context,
        string? expectedToken,
        string validPartition,
        string invalidPrefix,
        int ipv4Prefix,
        int ipv6Prefix)
    {
        var provided = context.Request.Headers["X-Internal-Token"].ToString();
        if (TokensMatch(expectedToken, provided))
            return validPartition;

        return invalidPrefix + ":" + PartitionKey(
            context, ipv4Prefix, ipv6Prefix, preferUser: false);
    }

    internal static bool TokensMatch(string? expected, string? provided)
    {
        if (string.IsNullOrWhiteSpace(expected) || string.IsNullOrWhiteSpace(provided))
            return false;

        // Hash both values so the comparison is fixed-time regardless of input length.
        var expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
        var providedHash = SHA256.HashData(Encoding.UTF8.GetBytes(provided));
        return CryptographicOperations.FixedTimeEquals(expectedHash, providedHash);
    }

    private static string PartitionKey(HttpContext context, int ipv4Prefix, int ipv6Prefix, bool preferUser)
    {
        if (preferUser)
        {
            var userId = context.User.FindFirst("UserId")?.Value;
            if (!string.IsNullOrEmpty(userId))
                return "user:" + userId;
        }

        var ipKey = RegistrationIp.ToPrefixKey(context.Connection.RemoteIpAddress, ipv4Prefix, ipv6Prefix);
        return "ip:" + ipKey;
    }

    private static FixedWindowRateLimiterOptions FixedWindow(int permitLimit, TimeSpan window) => new()
    {
        PermitLimit = permitLimit,
        Window = window,
        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
        QueueLimit = 0
    };

    private static TimeSpan Seconds(int seconds) => TimeSpan.FromSeconds(Math.Max(1, seconds));
}
