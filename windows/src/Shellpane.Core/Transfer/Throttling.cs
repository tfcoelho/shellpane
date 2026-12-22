using System.Diagnostics;

namespace Shellpane.Core.Transfer;

/// <summary>
/// A token bucket: on average no more than BytesPerSecond, with up to one second's worth as a burst.
/// 0 means no limit. One for downloads and one for uploads, shared by every transfer.
/// </summary>
public sealed class BandwidthLimiter
{
    public static readonly BandwidthLimiter Downloads = new();
    public static readonly BandwidthLimiter Uploads = new();

    readonly object _lock = new();
    double _available;
    long _last = Stopwatch.GetTimestamp();

    public int BytesPerSecond { get; private set; }

    public void SetLimit(int bytesPerSecond)
    {
        lock (_lock)
        {
            BytesPerSecond = Math.Max(0, bytesPerSecond);
            _available = BytesPerSecond;
            _last = Stopwatch.GetTimestamp();
        }
    }

    public Task TakeAsync(int bytes, CancellationToken cancellation = default)
    {
        TimeSpan wait;
        lock (_lock)
        {
            if (BytesPerSecond <= 0) return Task.CompletedTask;
            var now = Stopwatch.GetTimestamp();
            var elapsed = Stopwatch.GetElapsedTime(_last, now).TotalSeconds;
            _last = now;
            _available = Math.Min(BytesPerSecond, _available + elapsed * BytesPerSecond) - bytes;
            if (_available >= 0) return Task.CompletedTask;
            wait = TimeSpan.FromSeconds(-_available / BytesPerSecond);
        }
        return Task.Delay(wait, cancellation);
    }
}

/// <summary>Pause between chunks and between files. Cancelling still works while paused.</summary>
public sealed class PauseGate
{
    readonly object _lock = new();
    TaskCompletionSource? _resumed;

    public bool IsPaused
    {
        get { lock (_lock) return _resumed != null; }
    }

    public void Pause()
    {
        lock (_lock) _resumed ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public void Resume()
    {
        TaskCompletionSource? r;
        lock (_lock)
        {
            r = _resumed;
            _resumed = null;
        }
        r?.TrySetResult();
    }

    public Task WaitAsync(CancellationToken cancellation = default)
    {
        Task? wait;
        lock (_lock) wait = _resumed?.Task;
        return wait == null ? Task.CompletedTask : wait.WaitAsync(cancellation);
    }
}
