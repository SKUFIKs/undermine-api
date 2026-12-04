using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;
using UnderMineApi.Options;

namespace UnderMineApi.Middleware;

/// <summary>
/// Authenticates the external Telegram bot service for <c>/api/internal/v1/*</c>. The bot
/// sends a shared secret in <c>X-Internal-Token</c>; user JWTs are not accepted here.
/// Implemented as an authorization filter so it runs before model binding/validation.
/// </summary>
public sealed class InternalBotAuthFilter : IAsyncAuthorizationFilter
{
    public const string HeaderName = "X-Internal-Token";

    private readonly TelegramBotOptions _options;
    private readonly ILogger<InternalBotAuthFilter> _logger;

    public InternalBotAuthFilter(
        IOptions<TelegramBotOptions> options,
        ILogger<InternalBotAuthFilter> logger)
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
                "TELEGRAM_BOT_DISABLED",
                "Telegram bot integration is disabled.");
            return Task.CompletedTask;
        }

        var provided = context.HttpContext.Request.Headers[HeaderName].ToString();

        if (!TokensMatch(_options.InternalToken, provided))
        {
            _logger.LogWarning(
                "Rejected internal Telegram API request from {IP}: invalid X-Internal-Token",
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

        // Hash both values so the comparison is fixed-time regardless of the input length.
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

        // Let MVC write the response so ApiErrorNormalizationFilter can apply the same
        // envelope (and because writing directly from a filter conflicts with an
        // already-started response).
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
