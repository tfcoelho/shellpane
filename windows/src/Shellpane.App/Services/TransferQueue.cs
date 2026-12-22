using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia.Threading;
using Shellpane.App.Dialogs;
using Shellpane.Core.Sftp;
using Shellpane.Core.Storage;
using Shellpane.Core.Transfer;

namespace Shellpane.App.Services;

/// <summary>One copy or move in the transfers panel.</summary>
public sealed class TransferItem : INotifyPropertyChanged
{
    readonly CancellationTokenSource _cancel = new();
    readonly TransferMode _mode;
    readonly Location _from, _to;
    /// <summary>How far it was in the last few seconds, for its speed.</summary>
    readonly Queue<(long At, ulong Bytes)> _samples = new();
    readonly long _madeAt = Stopwatch.GetTimestamp();
    bool _waiting = true, _canGoSooner;

    /// <summary>Whether this copy or move changed files on that side: where it went to, and for a move also where it came from.</summary>
    public bool Changed(Location side) => IsSame(side, _to) || (_mode == TransferMode.Move && IsSame(side, _from));

    internal static bool IsSame(Location a, Location b) => (a, b) switch
    {
        (Location.Local, Location.Local) => true,
        (Location.Remote x, Location.Remote y) => x.Session.Key == y.Session.Key,
        _ => false,
    };

    internal TransferItem(string title, string destinationLabel, TransferMode mode, IReadOnlyList<FileEntry> entries, Location from, Location to, string folder, bool retrying)
    {
        (_mode, _from, _to) = (mode, from, to);
        (Entries, Folder, Retrying) = (entries, folder, retrying);
        Title = title;
        DestinationLabel = destinationLabel;
    }

    internal TransferMode Mode => _mode;
    internal Location From => _from;
    internal Location To => _to;
    internal IReadOnlyList<FileEntry> Entries { get; }
    internal string Folder { get; }
    /// <summary>A second go: what arrived the first time isn't copied again, or asked about.</summary>
    internal bool Retrying { get; }

    /// <summary>Once it's running.</summary>
    public TransferBatch? Batch { get; internal set; }
    public string Title { get; }
    public string DestinationLabel { get; }
    public BatchProgress Progress { get; private set; } = new();
    public CancellationToken Token => _cancel.Token;

    public double Fraction => Progress.BytesTotal > 0 ? Math.Min(1, (double)Progress.BytesDone / Progress.BytesTotal)
        : Progress.FilesTotal > 0 ? (double)Progress.FilesDone / Progress.FilesTotal : 0;

    public bool IsFinished => Progress.IsFinished;
    public bool IsPaused => Batch?.IsPaused == true;
    /// <summary>Its turn hasn't come yet.</summary>
    public bool IsWaiting => _waiting && !IsFinished;
    public bool IsRunning => !_waiting && !IsFinished;
    public bool CanRetry => Progress.State == BatchState.Failed;
    /// <summary>Another one is waiting ahead of it.</summary>
    public bool CanGoSooner
    {
        get => _canGoSooner;
        internal set { if (_canGoSooner != value) { _canGoSooner = value; Changed(); } }
    }

    public string Status => IsWaiting ? "Waiting for its turn" : Progress.State switch
    {
        BatchState.Planning => "Getting ready…",
        BatchState.WaitingForDecision => "Waiting for your answer",
        BatchState.Running when IsPaused => $"Paused · {Counts}",
        BatchState.Running => $"{Counts}{Pace} · {Progress.CurrentName}",
        BatchState.Done => Progress.Skipped > 0 ? $"Done · {Plural(Progress.Skipped, "item")} skipped" : $"Done · {Counts}",
        BatchState.Cancelled => Progress.FilesTotal > 0 ? $"Stopped after {Progress.FilesDone} of {Plural(Progress.FilesTotal, "file")}" : "Stopped",
        _ => Progress.FailureMessage ?? "Failed",
    };

    public bool HasProblems => Progress.Failures.Count > 0;
    public string Problems => string.Join("\n", Progress.Failures.Take(5).Select(f => $"{LastPart(f.Path)}: {f.Message}")) +
                              (Progress.Failures.Count > 5 ? $"\nand {Progress.Failures.Count - 5} more (all in the activity log)" : "");

    static string LastPart(string path) => path.TrimEnd('/', '\\').Split('/', '\\')[^1];

    string Counts => $"{Progress.FilesDone} of {Plural(Progress.FilesTotal, "file")}" +
                     (Progress.BytesTotal > 0 ? $" · {Format.Size(Progress.BytesDone)} of {Format.Size(Progress.BytesTotal)}" : "");

    /// <summary>How fast it's going, and once that has settled, how long is left.</summary>
    string Pace
    {
        get
        {
            if (Speed is not double speed || speed < 1) return "";
            var text = $" · {Format.Size((ulong)speed)}/s";
            if (Stopwatch.GetElapsedTime(_madeAt).TotalSeconds > 2 && Progress.BytesTotal > Progress.BytesDone)
                text += $" · {Format.Duration(TimeSpan.FromSeconds(Math.Min(1e6, (Progress.BytesTotal - Progress.BytesDone) / speed)))} left";
            return text;
        }
    }

    double? Speed
    {
        get
        {
            if (_samples.Count < 2) return null;
            var (first, last) = (_samples.Peek(), _samples.Last());
            var seconds = Stopwatch.GetElapsedTime(first.At, last.At).TotalSeconds;
            return seconds > 0.2 && last.Bytes >= first.Bytes ? (last.Bytes - first.Bytes) / seconds : null;
        }
    }

    static string Plural(int n, string w) => $"{n} {w}{(n == 1 ? "" : "s")}";

    internal void Begin()
    {
        _waiting = false;
        CanGoSooner = false;
        ChangedAll();
    }

    public void Update(BatchProgress p)
    {
        Progress = p;
        if (p.State == BatchState.Running && !IsPaused)
        {
            _samples.Enqueue((Stopwatch.GetTimestamp(), p.BytesDone));
            while (Stopwatch.GetElapsedTime(_samples.Peek().At).TotalSeconds > 3) _samples.Dequeue();
        }
        ChangedAll();
    }

    public void TogglePause()
    {
        if (Batch == null) return;
        if (Batch.IsPaused) Batch.Resume(); else Batch.Pause();
        _samples.Clear();
        Changed(nameof(IsPaused));
        Changed(nameof(Status));
    }

    public void Cancel()
    {
        Batch?.Resume();
        _cancel.Cancel();
        if (_waiting) Update(Progress with { State = BatchState.Cancelled });
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    static readonly string[] Shown = [nameof(Progress), nameof(Fraction), nameof(Status), nameof(IsFinished), nameof(IsWaiting), nameof(IsRunning), nameof(CanRetry), nameof(HasProblems), nameof(Problems)];
    void ChangedAll() { foreach (var name in Shown) Changed(name); }
}

/// <summary>Runs copies and moves, two at a time, shows them in the transfers panel, asks about conflicts, logs the outcome.</summary>
public sealed class TransferQueue
{
    readonly AppServices _app;
    int _running;

    public TransferQueue(AppServices app) => _app = app;

    /// <summary>In the order they were started; the waiting ones run top to bottom.</summary>
    public ObservableCollection<TransferItem> Items { get; } = [];

    /// <summary>How many run at once (each copies several files at a time itself). The rest wait.</summary>
    public int MostAtOnce { get; set; } = 2;

    /// <summary>Called on the UI thread when a batch finishes, with the destination's location and folder (to reload panes).</summary>
    public event Action<TransferItem>? Finished;
    /// <summary>One was added, started, finished, moved or removed.</summary>
    public event Action? Changed;

    public TransferItem Start(TransferMode mode, IReadOnlyList<FileEntry> entries, Location from, Location to, string destinationFolder) =>
        Add(mode, entries, from, to, destinationFolder, false);

    TransferItem Add(TransferMode mode, IReadOnlyList<FileEntry> entries, Location from, Location to, string destinationFolder, bool retrying)
    {
        var title = (mode == TransferMode.Copy ? "Copying " : "Moving ") +
                    (entries.Count == 1 ? $"“{entries[0].Name}”" : $"{entries.Count} items");
        var item = new TransferItem(title, $"to {to.Ops.LastComponent(destinationFolder)} on {to.Title}", mode, entries, from, to, destinationFolder, retrying);
        Items.Add(item);
        Pump();
        return item;
    }

    /// <summary>Starts what's waiting, in order, while there's room.</summary>
    void Pump()
    {
        while (_running < MostAtOnce && !_stopping.IsCancellationRequested && Items.FirstOrDefault(i => i.IsWaiting) is { } next)
        {
            _running++;
            next.Begin();
            _ = RunAsync(next);
        }
        var ahead = false;
        foreach (var i in Items)
        {
            i.CanGoSooner = i.IsWaiting && ahead;
            ahead |= i.IsWaiting;
        }
        Changed?.Invoke();
    }

    /// <summary>One that's waiting moves ahead of the one waiting before it.</summary>
    public void StartSooner(TransferItem item)
    {
        var at = Items.IndexOf(item);
        if (at < 0 || !item.IsWaiting) return;
        for (var i = at - 1; i >= 0; i--)
            if (Items[i].IsWaiting) { Items.Move(at, i); break; }
        Pump();
    }

    /// <summary>Another go at one that failed: what arrived already is skipped.</summary>
    public void Retry(TransferItem item)
    {
        if (!item.CanRetry || !Items.Remove(item)) return;
        Add(item.Mode, item.Entries, item.From, item.To, item.Folder, true);
    }

    public void ClearFinished()
    {
        foreach (var i in Items.Where(i => i.IsFinished).ToList()) Items.Remove(i);
        Pump();
    }

    async Task RunAsync(TransferItem item)
    {
        var (mode, folder) = (item.Mode, item.Folder);
        var (from, to) = (item.From, item.To);
        try
        {
            var progress = new ProgressFeed<BatchProgress>(item.Update);
            BatchProgress p;
            try
            {
                // A connection that dropped since is opened again first.
                (from, to) = (await from.LiveAsync(), await to.LiveAsync());
                var entries = item.Entries;
                if (item.Retrying && mode == TransferMode.Move)
                {
                    // What the first go moved isn't there any more.
                    var ops = from.Ops;
                    var there = await Task.Run(() => Task.WhenAll(entries.Select(async e => await ops.LstatAsync(e.Path).ConfigureAwait(false) != null)));
                    entries = entries.Where((_, i) => there[i]).ToList();
                }
                var target = to.Ops;
                var batch = item.Batch = new TransferBatch(mode, entries, from.Ops, target, folder,
                    conflict => Dispatcher.UIThread.InvokeAsync(() => ConflictDialog.AskAsync(conflict, target)),
                    progress.Report, _app.ParallelTransfers, skipIdentical: item.Retrying);
                await Task.Run(() => batch.RunAsync(item.Token));
                p = batch.Snapshot;
            }
            catch (Exception e)
            {
                p = item.Progress with { State = item.Token.IsCancellationRequested ? BatchState.Cancelled : BatchState.Failed, FailureMessage = e.Message };
            }
            progress.Stop();
            item.Update(p);
            var op = mode == TransferMode.Move ? LogOperation.Move
                : (from.IsRemote, to.IsRemote) switch { (true, false) => LogOperation.Download, (false, true) => LogOperation.Upload, _ => LogOperation.Copy };
            var result = p.State switch { BatchState.Done => LogResult.Ok, BatchState.Cancelled => LogResult.Skipped, _ => LogResult.Failed };
            var favorite = (to as Location.Remote)?.Session.FavoriteId ?? (from as Location.Remote)?.Session.FavoriteId;
            _app.Log.Record(op, folder, result, item.Title + " — " + item.Status, favorite);
            foreach (var f in p.Failures.Take(50)) _app.Log.Record(op, f.Path, LogResult.Failed, f.Message, favorite);
        }
        finally
        {
            _running--;
            Pump();
        }
        Finished?.Invoke(item);
        // One that failed stays, with what went wrong and Retry.
        if (item.CanRetry) return;
        try { await Task.Delay(DoneLingers, _stopping.Token); } catch (OperationCanceledException) { }
        if (Items.Remove(item)) Changed?.Invoke();
    }

    public void Dismiss(TransferItem item)
    {
        if (!item.IsFinished) item.Cancel();
        Items.Remove(item);
        Pump();
    }

    /// <summary>How long a finished transfer stays in the panel.</summary>
    public TimeSpan DoneLingers { get; set; } = TimeSpan.FromSeconds(4);
    readonly CancellationTokenSource _stopping = new();

    public void CancelAll()
    {
        _stopping.Cancel();
        foreach (var i in Items) if (!i.IsFinished) i.Cancel();
    }
}

public static class Format
{
    public static string Size(ulong bytes)
    {
        string[] units = ["bytes", "KB", "MB", "GB", "TB"];
        if (bytes < 1000) return bytes == 1 ? "1 byte" : $"{bytes} bytes";
        double v = bytes;
        var u = 0;
        while (v >= 1000 && u < units.Length - 1) { v /= 1000; u++; }
        return v < 10 ? $"{v:0.#} {units[u]}" : $"{v:0} {units[u]}";
    }

    /// <summary>"45 s", "3 min 20 s", "2 h 5 min".</summary>
    public static string Duration(TimeSpan t) => t.TotalSeconds < 60 ? $"{Math.Max(1, (int)t.TotalSeconds)} s"
        : t.TotalMinutes < 60 ? $"{(int)t.TotalMinutes} min{(t.Seconds > 0 && t.TotalMinutes < 10 ? $" {t.Seconds} s" : "")}"
        : $"{(int)t.TotalHours} h{(t.Minutes > 0 ? $" {t.Minutes} min" : "")}";

    /// <summary>File Explorer's Size column: whole kilobytes, rounded up ("1 KB", "45,213 KB").</summary>
    public static string ExplorerSize(ulong bytes) => bytes == 0 ? "0 KB" : $"{Math.Ceiling(bytes / 1024.0):N0} KB";

    /// <summary>File Explorer's Date modified column: the short date and time in Windows' format.</summary>
    public static string ExplorerDate(DateTimeOffset? d) => d is DateTimeOffset date ? date.ToLocalTime().ToString("g") : "";

    public static string Date(DateTimeOffset? d)
    {
        if (d is not DateTimeOffset date) return "";
        var local = date.ToLocalTime();
        var today = DateTime.Today;
        if (local.Date == today) return "Today " + local.ToString("t");
        if (local.Date == today.AddDays(-1)) return "Yesterday " + local.ToString("t");
        return local.ToString("g");
    }
}
