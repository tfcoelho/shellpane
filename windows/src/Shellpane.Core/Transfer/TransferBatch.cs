using Shellpane.Core.Sftp;

namespace Shellpane.Core.Transfer;

public enum ConflictChoice { Replace, Skip, KeepBoth, ReplaceIfNewer, Stop }

public sealed record Conflict(string Name, string DestinationFolder, FileAttributes Existing, FileAttributes Incoming,
                              int Remaining);

public sealed record ConflictDecision(ConflictChoice Choice, bool ApplyToAll = false);

public enum BatchState { Planning, Running, WaitingForDecision, Done, Cancelled, Failed }

public sealed record BatchFailure(string Path, string Message);

public sealed record BatchProgress
{
    public BatchState State { get; init; } = BatchState.Planning;
    /// <summary>Why it failed, for <see cref="BatchState.Failed"/>.</summary>
    public string? FailureMessage { get; init; }
    public int FilesDone { get; init; }
    public int FilesTotal { get; init; }
    public ulong BytesDone { get; init; }
    public ulong BytesTotal { get; init; }
    public string CurrentName { get; init; } = "";
    public int Skipped { get; init; }
    public IReadOnlyList<BatchFailure> Failures { get; init; } = [];

    public bool IsFinished => State is BatchState.Done or BatchState.Cancelled or BatchState.Failed;
}

public enum TransferMode { Copy, Move }

public sealed class TransferException : Exception
{
    public TransferException(string message) : base(message) { }

    public static TransferException IntoItself(string name) => new($"“{name}” can't be copied or moved into itself.");
    public static TransferException FolderLink(string name) => new($"“{name}” is a link to a folder. Open it and copy what's inside instead.");
    public static TransferException Unsupported() => new("Shellpane can't copy between these two places yet.");
}

/// <summary>
/// Copies or moves files and folders between two filesystems: plans the tree, creates folders, copies files
/// Parallel at a time, asks about conflicts one at a time (and remembers "apply to all"), keeps going past single
/// failures and reports them at the end. Cancel with the token passed to RunAsync.
/// </summary>
public sealed class TransferBatch
{
    readonly IFileSystemOps _from;
    readonly IFileSystemOps _to;
    readonly int _parallel;
    readonly bool _skipIdentical;
    readonly Func<Conflict, Task<ConflictDecision>> _resolver;
    readonly Action<BatchProgress>? _onProgress;
    readonly ConflictGate _gate = new();
    readonly PauseGate _pauseGate = new();
    readonly object _lock = new();
    BatchProgress _progress = new();
    readonly Dictionary<string, ulong> _inFlight = new();

    /// <param name="skipIdentical">Files already at the destination with the same size and modification time are skipped
    /// without asking. Used when retrying after a dropped connection.</param>
    public TransferBatch(TransferMode mode, IReadOnlyList<FileEntry> sources, IFileSystemOps from, IFileSystemOps to,
                         string destinationFolder, Func<Conflict, Task<ConflictDecision>> resolver,
                         Action<BatchProgress>? onProgress = null, int parallel = 3, bool skipIdentical = false)
    {
        Mode = mode;
        Sources = sources;
        _from = from;
        _to = to;
        DestinationFolder = destinationFolder;
        _resolver = resolver;
        _onProgress = onProgress;
        _parallel = Math.Max(1, parallel);
        _skipIdentical = skipIdentical;
    }

    public TransferMode Mode { get; }
    public IReadOnlyList<FileEntry> Sources { get; }
    public string DestinationFolder { get; }
    public IFileSystemOps From => _from;
    public IFileSystemOps To => _to;

    public void Pause() => _pauseGate.Pause();
    public void Resume() => _pauseGate.Resume();
    public bool IsPaused => _pauseGate.IsPaused;

    public BatchProgress Snapshot
    {
        get { lock (_lock) return _progress; }
    }

    void Update(Func<BatchProgress, BatchProgress> change)
    {
        BatchProgress p;
        lock (_lock)
        {
            _progress = change(_progress);
            p = _progress with { BytesDone = _progress.BytesDone + _inFlight.Values.Aggregate(0UL, (a, b) => a + b) };
        }
        _onProgress?.Invoke(p);
    }

    static BatchProgress Fail(BatchProgress p, string path, string message) =>
        p with { Failures = p.Failures.Append(new BatchFailure(path, message)).ToList() };

    // Plan

    internal sealed record FileJob(FileEntry Source, string Destination, string DestinationFolder);

    internal sealed class Plan
    {
        public List<string> Folders { get; } = [];                     // to create, parents first
        public List<(string, uint)> FolderTimes { get; } = [];         // destination folder → source folder's mtime
        public List<FileJob> Files { get; } = [];
        public List<string> SourceFoldersToRemove { get; } = [];       // for moves, deepest first
    }

    bool IsInside(string dest, string source)
    {
        var sep = _to.IsRemote ? "/" : Path.DirectorySeparatorChar.ToString();
        var cmp = _to.IsRemote ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return string.Equals(dest, source, cmp) || (dest + sep).StartsWith(source.TrimEnd('/', '\\') + sep, cmp);
    }

    /// <summary>Walks folders on the source side. Never copies a folder into itself.</summary>
    internal async Task<Plan> PlanAsync(CancellationToken cancellation)
    {
        var plan = new Plan();
        var lister = new ReadAhead(_from);
        foreach (var source in Sources)
        {
            cancellation.ThrowIfCancellationRequested();
            var dest = _to.Join(DestinationFolder, source.Name);
            if (_from.Identity == _to.Identity && IsInside(dest, source.Path)) throw TransferException.IntoItself(source.Name);
            await AddAsync(source, dest, DestinationFolder, plan, lister, cancellation).ConfigureAwait(false);
        }
        return plan;
    }

    async Task AddAsync(FileEntry entry, string dest, string folder, Plan plan, ReadAhead lister, CancellationToken cancellation)
    {
        switch (entry.Attributes.FileType)
        {
            case FileType.Directory:
                plan.Folders.Add(dest);
                if (entry.Attributes.ModificationTime is uint t) plan.FolderTimes.Add((dest, t));
                foreach (var child in (await lister.ListAsync(entry.Path).ConfigureAwait(false)).OrderBy(c => c.Name, StringComparer.Ordinal))
                {
                    cancellation.ThrowIfCancellationRequested();
                    await AddAsync(child, _to.Join(dest, child.Name), dest, plan, lister, cancellation).ConfigureAwait(false);
                }
                if (Mode == TransferMode.Move) plan.SourceFoldersToRemove.Add(entry.Path);  // after its own folders: deepest first
                break;
            case FileType.Symlink when entry.TargetType == FileType.Directory:
                // Following folder links could loop forever.
                throw TransferException.FolderLink(entry.Name);
            default:
                plan.Files.Add(new FileJob(entry, dest, folder));
                break;
        }
    }

    // Run

    public async Task RunAsync(CancellationToken cancellation = default)
    {
        Update(p => p with { State = BatchState.Planning });
        try
        {
            // A move within one filesystem is a rename: instant, whatever the size.
            if (Mode == TransferMode.Move && _from.Identity == _to.Identity)
            {
                await RenameAllAsync(cancellation).ConfigureAwait(false);
                return;
            }
            var plan = await PlanAsync(cancellation).ConfigureAwait(false);
            var total = plan.Files.Aggregate(0UL, (a, f) => a + (f.Source.Attributes.Size ?? 0));
            Update(p => p with { FilesTotal = plan.Files.Count, BytesTotal = total, State = BatchState.Running });
            var fresh = new HashSet<string>();
            foreach (var folder in plan.Folders)
            {
                cancellation.ThrowIfCancellationRequested();
                await MakeFolderAsync(folder, fresh).ConfigureAwait(false);
            }
            await CopyFilesAsync(plan.Files, cancellation).ConfigureAwait(false);
            // Folder dates last, deepest first: copying files into a folder changes its date.
            foreach (var (folder, time) in Enumerable.Reverse(plan.FolderTimes))
            {
                try { await _to.SetModificationTimeAsync(folder, time).ConfigureAwait(false); } catch { }
            }
            if (Mode == TransferMode.Move)
            {
                foreach (var folder in plan.SourceFoldersToRemove)
                {
                    try { await _from.RemoveDirectoryAsync(folder).ConfigureAwait(false); } catch { }  // stays if something inside was skipped
                }
            }
            Update(p => p.Failures.Count == 0
                ? p with { State = BatchState.Done }
                : p with { State = BatchState.Failed, FailureMessage = $"{Plural(p.Failures.Count, "item")} couldn't be copied" });
        }
        catch (OperationCanceledException)
        {
            Update(p => p with { State = BatchState.Cancelled });
        }
        catch (Exception e)
        {
            Update(p => p with { State = BatchState.Failed, FailureMessage = e.Message });
        }
    }

    /// <summary>
    /// Creates a destination folder unless it's there. Inside a folder this batch just made there's nothing yet, so it
    /// isn't looked for first (a round trip saved per folder); if it's there after all ("Docs" and "docs" from a server,
    /// onto a disk that ignores case), the two become one folder, as they would have.
    /// </summary>
    async Task MakeFolderAsync(string folder, HashSet<string> fresh)
    {
        var inFresh = fresh.Contains(_to.Parent(folder));
        if (!inFresh && await _to.LstatAsync(folder).ConfigureAwait(false) != null) return;
        try { await _to.MkdirAsync(folder).ConfigureAwait(false); }
        catch (Exception e) when (inFresh && e is not SftpConnectionClosedException)
        {
            if (await _to.LstatAsync(folder).ConfigureAwait(false) == null) throw;
            return;
        }
        fresh.Add(folder);
    }

    static string Plural(int n, string word) => $"{n} {word}{(n == 1 ? "" : "s")}";

    async Task RenameAllAsync(CancellationToken cancellation)
    {
        Update(p => p with { FilesTotal = Sources.Count, State = BatchState.Running });
        foreach (var source in Sources)
        {
            cancellation.ThrowIfCancellationRequested();
            var dest = _to.Join(DestinationFolder, source.Name);
            if (dest == source.Path) { Update(p => p with { FilesDone = p.FilesDone + 1, Skipped = p.Skipped + 1 }); continue; }
            if (IsInside(dest, source.Path) && !string.Equals(dest, source.Path, StringComparison.OrdinalIgnoreCase))
                throw TransferException.IntoItself(source.Name);
            Update(p => p with { CurrentName = source.Name });
            var existing = await _to.LstatAsync(dest).ConfigureAwait(false);
            if (existing != null)
            {
                var choice = await DecideAsync(new Conflict(source.Name, DestinationFolder, existing, source.Attributes, 0)).ConfigureAwait(false);
                if (choice == ConflictChoice.Stop) throw new OperationCanceledException();
                if (choice == ConflictChoice.Skip ||
                    (choice == ConflictChoice.ReplaceIfNewer && (source.Attributes.ModificationTime ?? 0) <= (existing.ModificationTime ?? 0)))
                {
                    Update(p => p with { FilesDone = p.FilesDone + 1, Skipped = p.Skipped + 1 });
                    continue;
                }
                if (choice == ConflictChoice.KeepBoth)
                {
                    var unique = await FileNames.UniqueNameAsync(source.Name,
                        async n => await _to.LstatAsync(_to.Join(DestinationFolder, n)).ConfigureAwait(false) != null).ConfigureAwait(false);
                    dest = _to.Join(DestinationFolder, unique);
                }
                else
                {
                    if (existing.FileType == FileType.Directory) await Tree.DeleteAsync(dest, _to, cancellation).ConfigureAwait(false);
                    else await _to.RemoveFileAsync(dest).ConfigureAwait(false);
                }
            }
            try
            {
                await _from.RenameAsync(source.Path, dest).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                Update(p => Fail(p, source.Path, e.Message));
            }
            Update(p => p with { FilesDone = p.FilesDone + 1 });
        }
        Update(p => p.Failures.Count == 0
            ? p with { State = BatchState.Done }
            : p with { State = BatchState.Failed, FailureMessage = $"{Plural(p.Failures.Count, "item")} couldn't be moved" });
    }

    async Task CopyFilesAsync(List<FileJob> files, CancellationToken cancellation)
    {
        var queue = new Queue<FileJob>(files);
        var running = new List<Task>();
        while (queue.Count > 0 || running.Count > 0)
        {
            while (running.Count < _parallel && queue.Count > 0)
            {
                var job = queue.Dequeue();
                running.Add(CopyAsync(job, cancellation));
            }
            var done = await Task.WhenAny(running).ConfigureAwait(false);
            running.Remove(done);
            await done.ConfigureAwait(false);  // a connection loss or a cancel stops the whole batch
        }
    }

    Task<ConflictChoice> DecideAsync(Conflict conflict) =>
        _gate.DecideAsync(conflict, async c =>
        {
            Update(p => p with { State = BatchState.WaitingForDecision });
            var d = await _resolver(c).ConfigureAwait(false);
            Update(p => p with { State = BatchState.Running });
            return d;
        });

    async Task CopyAsync(FileJob job, CancellationToken cancellation)
    {
        await _pauseGate.WaitAsync(cancellation).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        var name = job.Source.Name;
        Update(p => p with { CurrentName = name });
        var destination = job.Destination;
        var size = job.Source.Attributes.Size ?? 0;

        var existing = await _to.LstatAsync(destination).ConfigureAwait(false);
        if (existing != null)
        {
            if (_skipIdentical && existing.FileType != FileType.Directory && existing.Size == job.Source.Attributes.Size &&
                existing.ModificationTime == job.Source.Attributes.ModificationTime)
            {
                Update(p => p with { FilesDone = p.FilesDone + 1, Skipped = p.Skipped + 1, BytesDone = p.BytesDone + size });
                return;
            }
            int remaining;
            lock (_lock) remaining = _progress.FilesTotal - _progress.FilesDone - 1;
            var choice = await DecideAsync(new Conflict(name, job.DestinationFolder, existing, job.Source.Attributes, remaining)).ConfigureAwait(false);
            switch (choice)
            {
                case ConflictChoice.Stop:
                    throw new OperationCanceledException();
                case ConflictChoice.Skip:
                case ConflictChoice.ReplaceIfNewer when (job.Source.Attributes.ModificationTime ?? 0) <= (existing.ModificationTime ?? 0):
                    Update(p => p with { FilesDone = p.FilesDone + 1, Skipped = p.Skipped + 1, BytesDone = p.BytesDone + size });
                    return;
                case ConflictChoice.KeepBoth:
                    var folder = job.DestinationFolder;
                    var unique = await FileNames.UniqueNameAsync(name,
                        async n => await _to.LstatAsync(_to.Join(folder, n)).ConfigureAwait(false) != null).ConfigureAwait(false);
                    destination = _to.Join(folder, unique);
                    break;
                default:
                    if (existing.FileType == FileType.Directory)
                    {
                        Update(p => Fail(p, destination, "A folder with this name is in the way.") with { FilesDone = p.FilesDone + 1 });
                        return;
                    }
                    break;
            }
        }

        var key = job.Source.Path;
        try
        {
            await TransferFile.CopyAsync(job.Source, _from, _to, destination,
                (done, _) =>
                {
                    lock (_lock) _inFlight[key] = done;
                    Update(p => p);
                },
                (_, c) => _pauseGate.WaitAsync(c), cancellation).ConfigureAwait(false);
            lock (_lock) _inFlight.Remove(key);
            Update(p => p with { FilesDone = p.FilesDone + 1, BytesDone = p.BytesDone + size });
            if (Mode == TransferMode.Move)
            {
                try { await _from.RemoveFileAsync(job.Source.Path).ConfigureAwait(false); } catch { }
            }
        }
        catch (SftpConnectionClosedException)
        {
            throw;  // the whole batch stops; nothing else will work either
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            lock (_lock) _inFlight.Remove(key);
            Update(p => Fail(p, job.Source.Path, e.Message) with { FilesDone = p.FilesDone + 1, BytesDone = p.BytesDone + size });
        }
    }
}

public static class TransferFile
{
    /// <summary>
    /// Copies one file between any two places (this PC or a server, either side). Writes to a temporary name and renames
    /// at the end, so a half-done copy never sits under the real name. Keeps the modification time. Downloads and uploads
    /// go through the shared bandwidth limiters, then <paramref name="throttle"/> (e.g. a pause gate).
    /// </summary>
    public static async Task CopyAsync(FileEntry source, IFileSystemOps from, IFileSystemOps to, string destination,
                                       ProgressHandler? progress = null, Throttle? throttle = null,
                                       CancellationToken cancellation = default)
    {
        Throttle down = async (n, c) =>
        {
            await BandwidthLimiter.Downloads.TakeAsync(n, c).ConfigureAwait(false);
            if (throttle != null) await throttle(n, c).ConfigureAwait(false);
        };
        Throttle up = async (n, c) =>
        {
            await BandwidthLimiter.Uploads.TakeAsync(n, c).ConfigureAwait(false);
            if (throttle != null) await throttle(n, c).ConfigureAwait(false);
        };
        switch (from, to)
        {
            case (RemoteOps f, LocalOps):
                await f.Client.DownloadAsync(source.Path, destination, progress, down, cancellation).ConfigureAwait(false);
                break;
            case (LocalOps, RemoteOps t):
                await t.Client.UploadAsync(source.Path, destination, progress, up, cancellation).ConfigureAwait(false);
                break;
            case (LocalOps, LocalOps):
            {
                var part = Path.Combine(Path.GetDirectoryName(destination) ?? ".", PartialFiles.NameFor(Path.GetFileName(destination)));
                try
                {
                    await CopyLocalAsync(source.Path, part, progress, throttle, cancellation).ConfigureAwait(false);
                    File.SetLastWriteTimeUtc(part, File.GetLastWriteTimeUtc(source.Path));
                    File.Move(part, destination, overwrite: true);
                }
                catch
                {
                    try { File.Delete(part); } catch { }
                    throw;
                }
                break;
            }
            case (RemoteOps f, RemoteOps t):
            {
                // Through a temporary file on this PC: works between any two servers.
                var temp = Path.Combine(Path.GetTempPath(), "shellpane-" + Guid.NewGuid().ToString("N"));
                try
                {
                    var size = source.Attributes.Size ?? 0;
                    await f.Client.DownloadAsync(source.Path, temp, (d, _) => progress?.Invoke(d / 2, size), down, cancellation).ConfigureAwait(false);
                    await t.Client.UploadAsync(temp, destination, (d, _) => progress?.Invoke(size / 2 + d / 2, size), up, cancellation,
                                               permissions: source.Attributes.Permissions & 0x1FF).ConfigureAwait(false);
                }
                finally
                {
                    try { File.Delete(temp); } catch { }
                }
                break;
            }
            default:
                throw TransferException.Unsupported();
        }
    }

    static async Task CopyLocalAsync(string from, string to, ProgressHandler? progress, Throttle? throttle, CancellationToken cancellation)
    {
        await using var input = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16,
                                               FileOptions.Asynchronous | FileOptions.SequentialScan);
        // The size is known: the disk sets the space aside in one go, and says so now if there isn't enough.
        await using var output = new FileStream(to, new FileStreamOptions
        {
            Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None, BufferSize = 0, Options = FileOptions.Asynchronous,
            PreallocationSize = input.Length,
        });
        var total = (ulong)input.Length;
        var buffer = new byte[1 << 20];
        ulong done = 0;
        progress?.Invoke(0, total);
        int n;
        while ((n = await input.ReadAsync(buffer, cancellation).ConfigureAwait(false)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, n), cancellation).ConfigureAwait(false);
            done += (ulong)n;
            progress?.Invoke(done, total);
            if (throttle != null) await throttle(n, cancellation).ConfigureAwait(false);
        }
    }
}

/// <summary>One conflict question at a time; once someone ticks "apply to all", later conflicts don't ask.</summary>
internal sealed class ConflictGate
{
    readonly SemaphoreSlim _one = new(1, 1);
    ConflictChoice? _remembered;

    public async Task<ConflictChoice> DecideAsync(Conflict conflict, Func<Conflict, Task<ConflictDecision>> ask)
    {
        await _one.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_remembered is ConflictChoice r) return r;
            var d = await ask(conflict).ConfigureAwait(false);
            if (d.ApplyToAll || d.Choice == ConflictChoice.Stop) _remembered = d.Choice;
            return d.Choice;
        }
        finally
        {
            _one.Release();
        }
    }
}

public static class Tree
{
    /// <summary>Deletes a file or a whole folder tree. Remote deletes are permanent; callers confirm first.</summary>
    public static async Task DeleteAsync(string path, IFileSystemOps ops, CancellationToken cancellation = default)
    {
        var attrs = await ops.LstatAsync(path).ConfigureAwait(false);
        if (attrs == null) return;
        if (attrs.FileType == FileType.Directory)
        {
            await DeleteContentsAsync(path, ops, cancellation).ConfigureAwait(false);
            await ops.RemoveDirectoryAsync(path).ConfigureAwait(false);
        }
        else
        {
            await ops.RemoveFileAsync(path).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The listing says what each item is, so none is looked up again; files on a server are removed several at a time.
    /// Links are removed, never followed. The first failure stops it, once the removals already asked for are answered.
    /// </summary>
    static async Task DeleteContentsAsync(string folder, IFileSystemOps ops, CancellationToken cancellation)
    {
        var atOnce = ops.IsRemote ? 16 : 1;
        var removing = new Queue<Task>();
        try
        {
            foreach (var child in await ops.ListAsync(folder).ConfigureAwait(false))
            {
                cancellation.ThrowIfCancellationRequested();
                switch (child.Attributes.FileType)
                {
                    case FileType.Directory:
                        await DeleteContentsAsync(child.Path, ops, cancellation).ConfigureAwait(false);
                        await ops.RemoveDirectoryAsync(child.Path).ConfigureAwait(false);
                        break;
                    case FileType.Unknown:  // the server didn't say
                        await DeleteAsync(child.Path, ops, cancellation).ConfigureAwait(false);
                        break;
                    default:
                        if (removing.Count >= atOnce) await removing.Dequeue().ConfigureAwait(false);
                        removing.Enqueue(ops.RemoveFileAsync(child.Path));
                        break;
                }
            }
        }
        catch
        {
            try { await Task.WhenAll(removing).ConfigureAwait(false); } catch { }
            throw;
        }
        await Task.WhenAll(removing).ConfigureAwait(false);
    }
}
