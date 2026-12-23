using System.Collections.Concurrent;
using System.Threading.Channels;

namespace UnderMineApi.Services;

public sealed record CleanBuildArchiveJob(long ServerId, bool Force, string Actor);

public sealed record CleanBuildArchiveJobStatus(
    string Status,
    string? ErrorCode,
    string? Error,
    DateTimeOffset UpdatedAt);

/// <summary>
/// In-memory queue for clean archive generation. Building a full client archive can take
/// minutes, so the admin endpoint only enqueues the work and a single background worker
/// performs it without being tied to the HTTP request lifetime.
/// </summary>
public sealed class CleanBuildArchiveQueue
{
    private readonly Channel<CleanBuildArchiveJob> _channel =
        Channel.CreateUnbounded<CleanBuildArchiveJob>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

    private readonly ConcurrentDictionary<long, byte> _pending = new();
    private readonly ConcurrentDictionary<long, CleanBuildArchiveJobStatus> _statuses = new();

    public bool Enqueue(long serverId, bool force, string actor)
    {
        if (!_pending.TryAdd(serverId, 0))
            return false;

        _statuses[serverId] = new CleanBuildArchiveJobStatus(
            "queued",
            null,
            null,
            DateTimeOffset.UtcNow);

        if (_channel.Writer.TryWrite(new CleanBuildArchiveJob(serverId, force, actor ?? string.Empty)))
            return true;

        _pending.TryRemove(serverId, out _);
        _statuses.TryRemove(serverId, out _);
        return false;
    }

    public IAsyncEnumerable<CleanBuildArchiveJob> ReadAllAsync(CancellationToken ct) =>
        _channel.Reader.ReadAllAsync(ct);

    public void MarkGenerating(long serverId)
    {
        _statuses[serverId] = new CleanBuildArchiveJobStatus(
            "generating",
            null,
            null,
            DateTimeOffset.UtcNow);
    }

    public void MarkReady(long serverId)
    {
        _pending.TryRemove(serverId, out _);
        _statuses.TryRemove(serverId, out _);
    }

    public void MarkFailed(long serverId, string? errorCode, string? error)
    {
        _pending.TryRemove(serverId, out _);
        _statuses[serverId] = new CleanBuildArchiveJobStatus(
            "failed",
            errorCode,
            error ?? "Could not prepare the clean archive.",
            DateTimeOffset.UtcNow);
    }

    public bool TryGetStatus(long serverId, out CleanBuildArchiveJobStatus status) =>
        _statuses.TryGetValue(serverId, out status!);
}
