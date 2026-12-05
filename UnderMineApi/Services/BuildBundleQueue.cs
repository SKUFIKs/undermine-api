using System.Collections.Concurrent;
using System.Threading.Channels;

namespace UnderMineApi.Services;

/// <summary>
/// Small in-memory queue for build bundle repacks. The admin endpoint only enqueues an id;
/// the actual ZIP work runs on one background worker so HTTP requests stay fast.
/// </summary>
public sealed class BuildBundleQueue
{
    private readonly Channel<long> _channel = Channel.CreateUnbounded<long>(
        new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

    private readonly ConcurrentDictionary<long, byte> _pending = new();

    public bool Enqueue(long buildInstanceId)
    {
        if (!_pending.TryAdd(buildInstanceId, 0))
            return false;

        return _channel.Writer.TryWrite(buildInstanceId);
    }

    public IAsyncEnumerable<long> ReadAllAsync(CancellationToken ct) =>
        _channel.Reader.ReadAllAsync(ct);

    public void MarkCompleted(long buildInstanceId) =>
        _pending.TryRemove(buildInstanceId, out _);
}
