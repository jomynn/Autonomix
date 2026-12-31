using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Autonomix.Platform.Tasks;

/// <summary>In-memory hand-off between the API and the engine. The source of truth is the database.</summary>
public sealed class TaskQueue
{
    private readonly Channel<string> _channel = Channel.CreateUnbounded<string>();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _running = new();

    public void Enqueue(string taskId) => _channel.Writer.TryWrite(taskId);
    public IAsyncEnumerable<string> ReadAllAsync(CancellationToken ct) => _channel.Reader.ReadAllAsync(ct);

    /// <summary>False when the task is registered already: someone else has it in hand.</summary>
    public bool Register(string taskId, CancellationTokenSource cts) => _running.TryAdd(taskId, cts);
    /// <summary>Removes only the registration made with <paramref name="cts"/>.</summary>
    public void Unregister(string taskId, CancellationTokenSource cts) => _running.TryRemove(new KeyValuePair<string, CancellationTokenSource>(taskId, cts));

    /// <summary>Asks a running task to stop. Returns false when it is not running in this process.</summary>
    public bool SignalCancel(string taskId)
    {
        if (!_running.TryGetValue(taskId, out var cts)) return false;
        try { cts.Cancel(); } catch (ObjectDisposedException) { return false; }
        return true;
    }
}
