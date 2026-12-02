namespace Autonomix.Platform.Tasks;

/// <summary>
/// Wall-clock allowance of one task. It can be paused while the task waits for the Owner,
/// so a slow human decision does not use up the agent's time.
/// </summary>
public sealed class TaskBudget : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private TimeSpan _remaining;
    private DateTime _runningSince;
    private bool _paused;

    public TaskBudget(TimeSpan total)
    {
        _remaining = total;
        _runningSince = DateTime.UtcNow;
        _cts.CancelAfter(total);
    }

    public CancellationToken Token => _cts.Token;
    public bool Expired => _cts.IsCancellationRequested;

    public void Pause()
    {
        lock (_gate)
        {
            if (_paused || _cts.IsCancellationRequested) return;
            _remaining -= DateTime.UtcNow - _runningSince;
            if (_remaining < TimeSpan.FromSeconds(1)) _remaining = TimeSpan.FromSeconds(1);
            _paused = true;
            _cts.CancelAfter(Timeout.InfiniteTimeSpan);
        }
    }

    public void Resume()
    {
        lock (_gate)
        {
            if (!_paused || _cts.IsCancellationRequested) return;
            _paused = false;
            _runningSince = DateTime.UtcNow;
            _cts.CancelAfter(_remaining);
        }
    }

    public void Dispose() => _cts.Dispose();
}
