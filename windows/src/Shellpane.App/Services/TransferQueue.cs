using System.Collections.ObjectModel;
using System.ComponentModel;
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

    /// <summary>Whether this copy or move changed files on that side: where it went to, and for a move also where it came from.</summary>
    public bool Changed(Location side) => IsSame(side, _to) || (_mode == TransferMode.Move && IsSame(side, _from));

    static bool IsSame(Location a, Location b) => (a, b) switch
    {
        (Location.Local, Location.Local) => true,
        (Location.Remote x, Location.Remote y) => x.Session.Key == y.Session.Key,
        _ => false,
    };

    public TransferItem(TransferBatch batch, string title, string destinationLabel, TransferMode mode, Location from, Location to)
    {
        (_mode, _from, _to) = (mode, from, to);
        Batch = batch;
        Title = title;
        DestinationLabel = destinationLabel;
    }

    public TransferBatch Batch { get; }
    public string Title { get; }
    public string DestinationLabel { get; }
    public BatchProgress Progress { get; private set; } = new();
    public CancellationToken Token => _cancel.Token;

    public double Fraction => Progress.BytesTotal > 0 ? Math.Min(1, (double)Progress.BytesDone / Progress.BytesTotal)
        : Progress.FilesTotal > 0 ? (double)Progress.FilesDone / Progress.FilesTotal : 0;

    public bool IsFinished => Progress.IsFinished;
    public bool IsPaused => Batch.IsPaused;

    public string Status => Progress.State switch
    {
        BatchState.Planning => "Getting ready…",
        BatchState.WaitingForDecision => "Waiting for your answer",
        BatchState.Running when IsPaused => $"Paused · {Counts}",
        BatchState.Running => $"{Counts} · {Progress.CurrentName}",
        BatchState.Done => Progress.Skipped > 0 ? $"Done · {Plural(Progress.Skipped, "item")} skipped" : $"Done · {Counts}",
        BatchState.Cancelled => "Stopped",
        _ => Progress.FailureMessage ?? "Failed",
    };

    string Counts => $"{Progress.FilesDone} of {Plural(Progress.FilesTotal, "file")}" +
                     (Progress.BytesTotal > 0 ? $" · {Format.Size(Progress.BytesDone)} of {Format.Size(Progress.BytesTotal)}" : "");

    static string Plural(int n, string w) => $"{n} {w}{(n == 1 ? "" : "s")}";

    public void Update(BatchProgress p)
    {
        Progress = p;
        Changed(nameof(Progress));
        Changed(nameof(Fraction));
        Changed(nameof(Status));
        Changed(nameof(IsFinished));
    }

    public void TogglePause()
    {
        if (Batch.IsPaused) Batch.Resume(); else Batch.Pause();
        Changed(nameof(IsPaused));
        Changed(nameof(Status));
    }

    public void Cancel()
    {
        Batch.Resume();
        _cancel.Cancel();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>Runs copies and moves, shows them in the transfers panel, asks about conflicts, logs the outcome.</summary>
public sealed class TransferQueue
{
    readonly AppServices _app;

    public TransferQueue(AppServices app) => _app = app;

    public ObservableCollection<TransferItem> Items { get; } = [];

    /// <summary>Called on the UI thread when a batch finishes, with the destination's location and folder (to reload panes).</summary>
    public event Action<TransferItem>? Finished;

    public TransferItem Start(TransferMode mode, IReadOnlyList<FileEntry> entries, Location from, Location to, string destinationFolder)
    {
        var title = (mode == TransferMode.Copy ? "Copying " : "Moving ") +
                    (entries.Count == 1 ? $"“{entries[0].Name}”" : $"{entries.Count} items");
        TransferItem? item = null;
        var progress = new ProgressFeed<BatchProgress>(p => item?.Update(p));
        var batch = new TransferBatch(mode, entries, from.Ops, to.Ops, destinationFolder,
            conflict => Dispatcher.UIThread.InvokeAsync(() => ConflictDialog.AskAsync(conflict, to.Ops)),
            progress.Report,
            _app.ParallelTransfers);
        item = new TransferItem(batch, title, $"to {to.Ops.LastComponent(destinationFolder)} on {to.Title}", mode, from, to);
        Items.Insert(0, item);
        _ = RunAsync(item, progress, mode, from, to, destinationFolder);
        return item;
    }

    async Task RunAsync(TransferItem item, ProgressFeed<BatchProgress> progress, TransferMode mode, Location from, Location to, string destinationFolder)
    {
        await Task.Run(() => item.Batch.RunAsync(item.Token));
        progress.Stop();
        var p = item.Batch.Snapshot;
        item.Update(p);
        var op = mode == TransferMode.Move ? LogOperation.Move
            : (from.IsRemote, to.IsRemote) switch { (true, false) => LogOperation.Download, (false, true) => LogOperation.Upload, _ => LogOperation.Copy };
        var result = p.State switch { BatchState.Done => LogResult.Ok, BatchState.Cancelled => LogResult.Skipped, _ => LogResult.Failed };
        var favorite = (to as Location.Remote)?.Session.FavoriteId ?? (from as Location.Remote)?.Session.FavoriteId;
        _app.Log.Record(op, destinationFolder, result, item.Title + " — " + item.Status, favorite);
        foreach (var f in p.Failures.Take(50)) _app.Log.Record(op, f.Path, LogResult.Failed, f.Message, favorite);
        Finished?.Invoke(item);
        if (p.State == BatchState.Done && p.Failures.Count == 0)
        {
            try { await Task.Delay(DoneLingers, _stopping.Token); } catch (OperationCanceledException) { }
            Items.Remove(item);
        }
        else if (p.Failures.Count > 0)
        {
            var list = string.Join("\n", p.Failures.Take(30).Select(f => $"{f.Path}: {f.Message}"));
            await Dialogs.Dialogs.InformAsync(item.Title + " finished with problems", p.FailureMessage ?? "Some items couldn't be copied.", list);
        }
        else if (p.State == BatchState.Failed)
        {
            await Dialogs.Dialogs.InformAsync(item.Title + " stopped", p.FailureMessage ?? "The transfer stopped.");
        }
    }

    public void Dismiss(TransferItem item)
    {
        if (!item.IsFinished) item.Cancel();
        Items.Remove(item);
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
