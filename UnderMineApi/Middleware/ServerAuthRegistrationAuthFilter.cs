using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;
using UnderMineApi.Options;

namespace UnderMineApi.Middleware;

/// <summary>
/// Authenticates automatic Ed25519 public-key registration from game servers. The endpoint
/// is publicly routable, so a shared <c>X-Internal-Token</c> is the security boundary.
/// Uses <c>ServerAuth:KeyRegistrationToken</c> when configured, otherwise falls back to
/// <c>ServerChat:InternalToken</c> so existing server deployments can reuse one token.
/// </summary>
public sealed class ServerAuthRegistrationAuthFilter : IAsyncAuthorizationFilter
{
    public const string HeaderName = "X-Internal-Token";

    private readonly ServerAuthOptions _authOptions;
    private readonly ServerChatOptions _chatOptions;
    private readonly ILogger<ServerAuthRegistrationAuthFilter> _logger;

    public ServerAuthRegistrationAuthFilter(
        IOptions<ServerAuthOptions> authOptions,
        IOptions<ServerChatOptions> chatOptions,
        ILogger<ServerAuthRegistrationAuthFilter> logger)
    {
        _authOptions = authOptions.Value;
        _chatOptions = chatOptions.Value;
        _logger = logger;
    }

    public string ResolveToken()
    {
        var token = !string.IsNullOrWhiteSpace(_authOptions.KeyRegistrationToken)
            ? _authOptions.KeyRegistrationToken
            : _chatOptions.InternalToken ?? string.Empty;
        token = token.Trim();
        return token.Length >= 32 ? token : string.Empty;
    }

    public Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        var expected = ResolveToken();
        if (string.IsNullOrWhiteSpace(expected))
        {
            SetErrorResult(
                context,
                StatusCodes.Status503ServiceUnavailable,
                "SERVER_AUTH_REGISTRATION_DISABLED",
                "Automatic server auth key registration is disabled.");
            return Task.CompletedTask;
        }

        var provided = context.HttpContext.Request.Headers[HeaderName].ToString();
        if (!TokensMatch(expected, provided))
        {
            _logger.LogWarning(
                "Rejected server auth key registration from {IP}: invalid X-Internal-Token",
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
