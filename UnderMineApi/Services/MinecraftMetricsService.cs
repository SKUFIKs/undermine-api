using System.Globalization;
using System.Net;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace UnderMineApi.Services;

public sealed record MinecraftMetricsResult(
    bool Success,
    int? PlayersOnline,
    int? PlayersMax,
    double? Tps,
    double? Mspt,
    long? UptimeSeconds,
    double? TickCount,
    double? TickSum,
    string? Error)
{
    public static MinecraftMetricsResult Failed(string error) => new(
        Success: false,
        PlayersOnline: null,
        PlayersMax: null,
        Tps: null,
        Mspt: null,
        UptimeSeconds: null,
        TickCount: null,
        TickSum: null,
        Error: error);
}

public interface IMinecraftMetricsService
{
    Task<MinecraftMetricsResult> ScrapeAsync(
        string metricsUrl,
        bool skipTlsVerify,
        double? previousTickCount,
        double? previousTickSum,
        long? previousCheckedAt,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Scrapes a Prometheus exporter endpoint of a Minecraft server and extracts players, TPS,
/// MSPT and process uptime. The direct scrape keeps the API independent from Prometheus;
/// any standard Prometheus text endpoint can be configured per server.
/// </summary>
public sealed class MinecraftMetricsService : IMinecraftMetricsService
{
    public const string HttpClientName = "ServerMetrics";
    public const string InsecureHttpClientName = "ServerMetricsInsecure";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<MinecraftMetricsService> _logger;
    private readonly TimeSpan _timeout;
    private readonly int _maxResponseBytes;

    public MinecraftMetricsService(
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        ILogger<MinecraftMetricsService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _timeout = TimeSpan.FromSeconds(Math.Clamp(
            configuration.GetValue("ServerStats:TimeoutSeconds", 5), 1, 30));
        _maxResponseBytes = Math.Clamp(
            configuration.GetValue("ServerStats:MaxResponseBytes", 1024 * 1024),
            1024,
            8 * 1024 * 1024);
    }

    public async Task<MinecraftMetricsResult> ScrapeAsync(
        string metricsUrl,
        bool skipTlsVerify,
        double? previousTickCount,
        double? previousTickSum,
        long? previousCheckedAt,
        CancellationToken cancellationToken = default)
    {
        if (!TryNormalizeUrl(metricsUrl, out var uri, out var urlError))
            return MinecraftMetricsResult.Failed(urlError);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_timeout);

        try
        {
            var client = _httpClientFactory.CreateClient(
                skipTlsVerify ? InsecureHttpClientName : HttpClientName);

            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.TryAddWithoutValidation("Accept", "text/plain");

            using var response = await client.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);

            if (!response.IsSuccessStatusCode)
            {
                return MinecraftMetricsResult.Failed(
                    $"Metrics endpoint returned HTTP {(int)response.StatusCode}.");
            }

            if (response.Content.Headers.ContentLength is long length &&
                length > _maxResponseBytes)
            {
                return MinecraftMetricsResult.Failed(
                    $"Metrics response exceeds {_maxResponseBytes} bytes.");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token);
            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            var total = 0;

            while (true)
            {
                var read = await stream.ReadAsync(chunk, timeoutCts.Token);
                if (read == 0)
                    break;

                total += read;
                if (total > _maxResponseBytes)
                {
                    return MinecraftMetricsResult.Failed(
                        $"Metrics response exceeds {_maxResponseBytes} bytes.");
                }

                buffer.Write(chunk, 0, read);
            }

            var text = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var snapshot = MinecraftMetricsParser.Parse(text, now);
            if (snapshot == null)
                return MinecraftMetricsResult.Failed("Metrics response did not contain known metrics.");

            var (tps, mspt) = ResolveTps(
                snapshot, previousTickCount, previousTickSum, previousCheckedAt, now);

            return new MinecraftMetricsResult(
                Success: true,
                PlayersOnline: snapshot.PlayersOnline,
                PlayersMax: snapshot.PlayersMax,
                Tps: tps,
                Mspt: mspt,
                UptimeSeconds: snapshot.UptimeSeconds,
                TickCount: snapshot.TickCount,
                TickSum: snapshot.TickSum,
                Error: null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return MinecraftMetricsResult.Failed("Timeout while reading the metrics endpoint.");
        }
        catch (HttpRequestException ex)
        {
            _logger.LogDebug(ex, "Metrics scrape failed for {Host}", uri.Host);
            return MinecraftMetricsResult.Failed(FormatHttpError(ex));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Metrics scrape failed for {Host}", uri.Host);
            return MinecraftMetricsResult.Failed(Truncate(ex.Message, 500));
        }
    }

    internal static (double? Tps, double? Mspt) ResolveTps(
        MinecraftMetricsSnapshot snapshot,
        double? previousTickCount,
        double? previousTickSum,
        long? previousCheckedAt,
        long now)
    {
        var tps = snapshot.Tps;
        var mspt = snapshot.Mspt;

        if (tps.HasValue)
            return (Math.Clamp(tps.Value, 0, 20), mspt ?? (tps.Value > 0 ? 1000 / tps.Value : null));

        if (snapshot.TickCount is not > 0 || snapshot.TickSum is not >= 0)
            return (null, null);

        // Prefer the counter delta between scrapes: the lifetime average hides recent lag.
        if (previousTickCount is > 0 &&
            previousTickSum is >= 0 &&
            previousCheckedAt is > 0 &&
            now > previousCheckedAt.Value)
        {
            var tickDelta = snapshot.TickCount.Value - previousTickCount.Value;
            var sumDelta = snapshot.TickSum.Value - previousTickSum.Value;
            var seconds = now - previousCheckedAt.Value;

            if (tickDelta > 0 && sumDelta >= 0 && seconds > 0)
            {
                var estimated = Math.Clamp(tickDelta / seconds, 0, 20);
                return (estimated, sumDelta / tickDelta * 1000);
            }
        }

        // First scrape after startup or an API restart: fall back to the lifetime average.
        var averageTickSeconds = snapshot.TickSum.Value / snapshot.TickCount.Value;
        if (averageTickSeconds <= 0)
            return (null, null);

        return (Math.Clamp(1 / averageTickSeconds, 0, 20), averageTickSeconds * 1000);
    }

    private static bool TryNormalizeUrl(string? value, out Uri uri, out string error)
    {
        uri = null!;
        error = "Metrics URL is invalid.";

        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            error = "Metrics URL is not configured.";
            return false;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed) ||
            (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
        {
            error = "Metrics URL must be an absolute HTTP or HTTPS URL.";
            return false;
        }

        if (!string.IsNullOrEmpty(parsed.UserInfo))
        {
            error = "Metrics URL must not contain credentials.";
            return false;
        }

        uri = parsed;
        error = string.Empty;
        return true;
    }

    private static string FormatHttpError(HttpRequestException exception)
    {
        if (exception.StatusCode.HasValue)
            return $"Metrics endpoint returned HTTP {(int)exception.StatusCode.Value}.";

        return exception.HttpRequestError switch
        {
            HttpRequestError.NameResolutionError => "Metrics host could not be resolved.",
            HttpRequestError.ConnectionError => "Could not connect to the metrics endpoint.",
            HttpRequestError.SecureConnectionError => "TLS error while contacting the metrics endpoint.",
            HttpRequestError.ProxyTunnelError => "Proxy error while contacting the metrics endpoint.",
            _ => "Metrics request failed."
        };
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];
}
