using System.Collections.Concurrent;

namespace UnderMineApi.Services;

/// <summary>
/// In-memory anti-flapping state for server notifications. Counters start at zero when the
/// API process starts and are kept per server with a lock around each tracker.
/// </summary>
public sealed class ServerAlertState
{
    private readonly ConcurrentDictionary<long, ServerAlertTracker> _trackers = new();

    internal ServerAlertTracker GetTracker(long serverId) =>
        _trackers.GetOrAdd(serverId, _ => new ServerAlertTracker());

    /// <summary>Drops state when a server is inactive or removed to avoid false recovery alerts.</summary>
    public void Reset(long serverId) => _trackers.TryRemove(serverId, out _);
}

internal sealed class ServerAlertTracker
{
    private readonly object _gate = new();
    private int _consecutiveFailures;
    private bool _downAlertSent;
    private long? _outageToken;
    private int _consecutiveLowTps;
    private long? _lastLowTpsAlertAtUnix;

    public ServerPingTransition ObservePing(
        bool isOnline,
        long now,
        long? lastSuccessAt,
        int failureThreshold)
    {
        lock (_gate)
        {
            if (isOnline)
            {
                var wasDown = _downAlertSent;
                var outageToken = _outageToken;
                long? downtimeSeconds = null;
                if (wasDown && _outageToken.HasValue)
                    downtimeSeconds = Math.Max(0, now - _outageToken.Value);

                _consecutiveFailures = 0;
                _downAlertSent = false;
                _outageToken = null;

                return new ServerPingTransition(false, wasDown, null, downtimeSeconds, outageToken);
            }

            if (_consecutiveFailures < int.MaxValue)
                _consecutiveFailures++;

            if (!_downAlertSent &&
                _consecutiveFailures >= Math.Max(1, failureThreshold))
            {
                _downAlertSent = true;
                _outageToken = lastSuccessAt ?? now;
                return new ServerPingTransition(true, false, lastSuccessAt, null, _outageToken);
            }

            return default;
        }
    }

    public bool ObserveTps(
        bool hasValidSample,
        double? tps,
        double threshold,
        int samples,
        int cooldownMinutes,
        long now,
        out long triggeredAtUnix)
    {
        triggeredAtUnix = now;

        lock (_gate)
        {
            if (threshold <= 0)
            {
                _consecutiveLowTps = 0;
                return false;
            }

            if (!hasValidSample || !tps.HasValue || tps.Value >= threshold)
            {
                _consecutiveLowTps = 0;
                return false;
            }

            if (_consecutiveLowTps < int.MaxValue)
                _consecutiveLowTps++;

            if (_consecutiveLowTps < Math.Max(1, samples))
                return false;

            var cooldownSeconds = Math.Max(0, cooldownMinutes) * 60L;
            if (_lastLowTpsAlertAtUnix.HasValue &&
                cooldownSeconds > 0 &&
                now - _lastLowTpsAlertAtUnix.Value < cooldownSeconds)
            {
                return false;
            }

            _lastLowTpsAlertAtUnix = now;
            return true;
        }
    }
}

internal readonly record struct ServerPingTransition(
    bool EmitDown,
    bool EmitUp,
    long? LastSuccessAt,
    long? DowntimeSeconds,
    long? OutageToken);
