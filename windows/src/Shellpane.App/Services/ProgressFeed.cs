using System.Diagnostics;
using Avalonia.Threading;

namespace Shellpane.App.Services;

/// <summary>
/// Passes progress to the UI at a pace people can see. A fast copy reports thousands of times a second (once per chunk);
/// showing each one would keep the window busy redrawing. Only the latest is shown, about 20 times a second.
/// </summary>
sealed class ProgressFeed<T>(Action<T> show)
{
    static readonly TimeSpan Pace = TimeSpan.FromMilliseconds(50);
    readonly object _lock = new();
    T? _latest;
    long _shownAt;
    bool _queued, _stopped;

    /// <summary>From any thread.</summary>
    public void Report(T progress)
    {
        TimeSpan wait;
        lock (_lock)
        {
            _latest = progress;
            if (_queued || _stopped) return;
            _queued = true;
            wait = _shownAt == 0 ? TimeSpan.Zero : Pace - Stopwatch.GetElapsedTime(_shownAt);
        }
        if (wait <= TimeSpan.Zero) Dispatcher.UIThread.Post(Show);
        else _ = LaterAsync(wait);
    }

    /// <summary>The work is done and its outcome is about to be shown: nothing from here may overwrite it.</summary>
    public void Stop()
    {
        lock (_lock) _stopped = true;
    }

    async Task LaterAsync(TimeSpan wait)
    {
        await Task.Delay(wait).ConfigureAwait(false);
        Dispatcher.UIThread.Post(Show);
    }

    void Show()
    {
        T latest;
        lock (_lock)
        {
            _queued = false;
            if (_stopped) return;
            latest = _latest!;
            _shownAt = Stopwatch.GetTimestamp();
        }
        show(latest);
    }
}
