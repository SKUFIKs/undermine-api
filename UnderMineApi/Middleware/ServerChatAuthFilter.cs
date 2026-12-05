using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;
using UnderMineApi.Options;

namespace UnderMineApi.Middleware;

/// <summary>
/// Authenticates the authmod chat ingest endpoint with a shared <c>X-Internal-Token</c>.
/// The endpoint is publicly routable because game servers cannot reach the private
/// <c>/api/internal</c> surface, so the token is the security boundary.
/// </summary>
public sealed class ServerChatAuthFilter : IAsyncAuthorizationFilter
{
    public const string HeaderName = "X-Internal-Token";

    private readonly ServerChatOptions _options;
    private readonly ILogger<ServerChatAuthFilter> _logger;

    public ServerChatAuthFilter(
        IOptions<ServerChatOptions> options,
        ILogger<ServerChatAuthFilter> logger)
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
                "SERVER_CHAT_DISABLED",
                "Server chat ingestion is disabled.");
            return Task.CompletedTask;
        }

        var provided = context.HttpContext.Request.Headers[HeaderName].ToString();
        if (!TokensMatch(_options.InternalToken, provided))
        {
            _logger.LogWarning(
                "Rejected server chat request from {IP}: invalid X-Internal-Token",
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
