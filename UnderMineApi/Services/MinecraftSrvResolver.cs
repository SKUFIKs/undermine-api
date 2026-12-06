using DnsClient;
using DnsClient.Protocol;
using Microsoft.Extensions.Logging;

namespace UnderMineApi.Services;

/// <summary>A Minecraft SRV target and port resolved from <c>_minecraft._tcp.&lt;host&gt;</c>.</summary>
public sealed record MinecraftSrvRecord(string Target, int Port);

public interface IMinecraftSrvResolver
{
    /// <summary>
    /// Returns the SRV target for a Minecraft hostname, or <c>null</c> when the hostname has
    /// no SRV record (the caller then keeps the default port 25565).
    /// </summary>
    Task<MinecraftSrvRecord?> ResolveAsync(string host, CancellationToken ct = default);
}

/// <summary>
/// Resolves Minecraft SRV records the same way the game client does. Server List Ping does
/// not use SRV by itself, so without this the API would ping port 25565 even when the
/// actual server is published on another port through <c>_minecraft._tcp</c>.
/// </summary>
public sealed class MinecraftSrvResolver : IMinecraftSrvResolver
{
    private readonly ILookupClient _client;
    private readonly ILogger<MinecraftSrvResolver> _logger;

    public MinecraftSrvResolver(ILogger<MinecraftSrvResolver> logger)
        : this(CreateClient(), logger)
    {
    }

    internal MinecraftSrvResolver(ILookupClient client, ILogger<MinecraftSrvResolver> logger)
    {
        _client = client;
        _logger = logger;
    }

    private static ILookupClient CreateClient()
    {
        var nameServers = ResolveSystemNameServers();
        var options = nameServers.Length > 0
            ? new LookupClientOptions(nameServers)
            : new LookupClientOptions();

        options.Timeout = TimeSpan.FromSeconds(3);
        options.Retries = 1;
        options.UseCache = true;
        options.CacheFailedResults = false;

        return new LookupClient(options);
    }

    /// <summary>
    /// Reads DNS servers from the OS configuration. The native resolver is used first
    /// because it reads <c>/etc/resolv.conf</c> in Linux containers, where the default
    /// network-interface lookup can come up empty and fall back to public DNS.
    /// </summary>
    private static NameServer[] ResolveSystemNameServers()
    {
        try
        {
            var native = NameServer.ResolveNameServersNative();
            if (native.Count > 0)
                return native.ToArray();
        }
        catch
        {
            // Fall through to the managed resolver.
        }

        try
        {
            return NameServer.ResolveNameServers().ToArray();
        }
        catch
        {
            return Array.Empty<NameServer>();
        }
    }

    public async Task<MinecraftSrvRecord?> ResolveAsync(string host, CancellationToken ct = default)
    {
        var normalizedHost = host?.Trim().TrimEnd('.');
        if (string.IsNullOrEmpty(normalizedHost))
            return null;

        var queryName = $"_minecraft._tcp.{normalizedHost}";

        try
        {
            var response = await _client
                .QueryAsync(queryName, QueryType.SRV, cancellationToken: ct)
                .ConfigureAwait(false);

            var records = response.Answers.SrvRecords().ToList();
            if (records.Count == 0)
                return null;

            var record = records
                .Where(r => !string.IsNullOrWhiteSpace(r.Target.Value) && r.Target.Value.TrimEnd('.') != ".")
                .OrderBy(r => r.Priority)
                .ThenByDescending(r => r.Weight)
                .FirstOrDefault();

            if (record == null)
            {
                // RFC 2782: a target of "." explicitly means the service is unavailable.
                _logger.LogDebug("Minecraft SRV {Query} reports the service as unavailable", queryName);
                return new MinecraftSrvRecord(".", 0);
            }

            var target = record.Target.Value.TrimEnd('.');
            if (string.IsNullOrEmpty(target))
                return null;

            _logger.LogDebug(
                "Resolved Minecraft SRV {Query} -> {Target}:{Port} (priority {Priority}, weight {Weight})",
                queryName,
                target,
                record.Port,
                record.Priority,
                record.Weight);

            return new MinecraftSrvRecord(target, record.Port);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // A missing or failing DNS server must not turn into a false offline status;
            // fall back to the default port and let the normal ping decide.
            _logger.LogDebug(ex, "Minecraft SRV lookup failed for {Host}", normalizedHost);
            return null;
        }
    }
}
