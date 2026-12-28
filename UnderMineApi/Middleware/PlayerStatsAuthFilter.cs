using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;
using UnderMineApi.Options;

namespace UnderMineApi.Middleware;

/// <summary>
/// Authenticates the authmod player-statistics ingest endpoint with a dedicated shared
/// <c>X-Internal-Token</c>. The endpoint is publicly routable, so the token is the security
/// boundary; the chat token and the auth-key registration token are never accepted here.
/// </summary>
public sealed class PlayerStatsAuthFilter : IAsyncAuthorizationFilter
{
    public const string HeaderName = "X-Internal-Token";

    private readonly PlayerStatsOptions _options;
    private readonly ILogger<PlayerStatsAuthFilter> _logger;

    public PlayerStatsAuthFilter(
        IOptions<PlayerStatsOptions> options,
        ILogger<PlayerStatsAuthFilter> logger)
    {
        _options = options.Value;
        _logger = logger;
    }

    public Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        if (!_options.Enabled)
        {
            SetErrorResult(
                context,
                StatusCodes.Status503ServiceUnavailable,
                "PLAYER_STATS_DISABLED",
                "Player statistics ingestion is disabled.");
            return Task.CompletedTask;
        }

        var provided = context.HttpContext.Request.Headers[HeaderName].ToString();
        if (!TokensMatch(_options.InternalToken, provided))
        {
            _logger.LogWarning(
                "Rejected player statistics request from {IP}: invalid X-Internal-Token",
                context.HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown");

            SetErrorResult(
                context,
                StatusCodes.Status401Unauthorized,
                "UNAUTHORIZED",
                "A valid X-Internal-Token header is required.");
        }

        return Task.CompletedTask;
    }

    private static bool TokensMatch(string expected, string provided)
    {
        if (string.IsNullOrWhiteSpace(expected) || string.IsNullOrWhiteSpace(provided))
            return false;

        var expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
        var providedHash = SHA256.HashData(Encoding.UTF8.GetBytes(provided));

        return CryptographicOperations.FixedTimeEquals(expectedHash, providedHash);
    }

    private static void SetErrorResult(
        AuthorizationFilterContext context,
        int statusCode,
        string error,
        string message)
    {
        var http = context.HttpContext;
        var requestId = http.Items.TryGetValue("RequestId", out var id)
            ? id?.ToString()
            : null;

        context.Result = new ObjectResult(new
        {
            status = statusCode,
            error,
            message,
            request_id = requestId
        })
        {
            StatusCode = statusCode
        };
    }
}
