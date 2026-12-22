using System.Text;
using System.Text.Json.Serialization;
using Shellpane.Core.Sftp;

namespace Shellpane.Core.Transfer;

[JsonConverter(typeof(SyncDirectionConverter))]
public enum SyncDirection { LeftToRight, RightToLeft, Both }

[JsonConverter(typeof(SyncUpdateByConverter))]
public enum SyncUpdateBy { Date, Size, DateOrSize, Never }

/// <summary>The same raw values as the database and the Mac app's backups: "left_to_right", "date_or_size"…</summary>
public sealed class SyncDirectionConverter : JsonConverter<SyncDirection>
{
    public override SyncDirection Read(ref System.Text.Json.Utf8JsonReader reader, Type t, System.Text.Json.JsonSerializerOptions o) =>
        SyncEnumNames.ParseDirection(reader.GetString());
    public override void Write(System.Text.Json.Utf8JsonWriter writer, SyncDirection value, System.Text.Json.JsonSerializerOptions o) =>
        writer.WriteStringValue(value.Raw());
}

public sealed class SyncUpdateByConverter : JsonConverter<SyncUpdateBy>
{
    public override SyncUpdateBy Read(ref System.Text.Json.Utf8JsonReader reader, Type t, System.Text.Json.JsonSerializerOptions o) =>
        SyncEnumNames.ParseUpdateBy(reader.GetString());
    public override void Write(System.Text.Json.Utf8JsonWriter writer, SyncUpdateBy value, System.Text.Json.JsonSerializerOptions o) =>
        writer.WriteStringValue(value.Raw());
}

public static class SyncEnumNames
{
    public static string Raw(this SyncDirection d) => d switch
    {
        SyncDirection.LeftToRight => "left_to_right", SyncDirection.RightToLeft => "right_to_left", _ => "both",
    };

    public static SyncDirection ParseDirection(string? s) => s switch
    {
        "right_to_left" => SyncDirection.RightToLeft, "both" => SyncDirection.Both, _ => SyncDirection.LeftToRight,
    };

    public static string Raw(this SyncUpdateBy u) => u switch
    {
        SyncUpdateBy.Size => "size", SyncUpdateBy.DateOrSize => "date_or_size", SyncUpdateBy.Never => "never", _ => "date",
    };

    public static SyncUpdateBy ParseUpdateBy(string? s) => s switch
    {
        "size" => SyncUpdateBy.Size, "date_or_size" => SyncUpdateBy.DateOrSize, "never" => SyncUpdateBy.Never, _ => SyncUpdateBy.Date,
    };
}

/// <summary>Compare two folder trees (each on this PC or a server), show what would change, then do it. Mirrors the synclets table.</summary>
public sealed record SyncOptions
{
    [JsonPropertyName("direction")] public SyncDirection Direction { get; init; } = SyncDirection.LeftToRight;
    [JsonPropertyName("subfolders")] public bool Subfolders { get; init; } = true;
    [JsonPropertyName("includeHidden")] public bool IncludeHidden { get; init; }
    [JsonPropertyName("addMissing")] public bool AddMissing { get; init; } = true;
    [JsonPropertyName("skipEmptyFolders")] public bool SkipEmptyFolders { get; init; }
    [JsonPropertyName("updateBy")] public SyncUpdateBy UpdateBy { get; init; } = SyncUpdateBy.Date;
    /// <summary>Remove items from the target that aren't in the source. Off by default; never in two-way sync.</summary>
    [JsonPropertyName("deleteOrphans")] public bool DeleteOrphans { get; init; }
    /// <summary>Seconds added to the right side's times (servers with a wrong clock).</summary>
    [JsonPropertyName("timeOffset")] public int TimeOffset { get; init; }
    /// <summary>Glob patterns matched against names and relative paths: "*.log", "node_modules", "cache/*".</summary>
    [JsonPropertyName("excludes")] public IReadOnlyList<string> Excludes { get; init; } = [];
    /// <summary>Times closer than this count as equal (FAT and some servers store 2-second times).</summary>
    [JsonPropertyName("tolerance")] public int Tolerance { get; init; } = 2;

    [JsonIgnore] public bool IsValid => !(Direction == SyncDirection.Both && DeleteOrphans);

    public bool Equals(SyncOptions? other) => other is not null && Direction == other.Direction && Subfolders == other.Subfolders &&
        IncludeHidden == other.IncludeHidden && AddMissing == other.AddMissing && SkipEmptyFolders == other.SkipEmptyFolders &&
        UpdateBy == other.UpdateBy && DeleteOrphans == other.DeleteOrphans && TimeOffset == other.TimeOffset &&
        Tolerance == other.Tolerance && Excludes.SequenceEqual(other.Excludes);

    public override int GetHashCode() => HashCode.Combine(Direction, Subfolders, UpdateBy, DeleteOrphans, TimeOffset);
}

public enum SyncAction { CopyToRight, CopyToLeft, DeleteRight, DeleteLeft, CreateFolderRight, CreateFolderLeft, Conflict, Same }

public sealed record SyncItem(string RelativePath, bool IsDirectory, FileAttributes? Left, FileAttributes? Right, SyncAction Action,
                              string Reason, bool Included, string? ConflictReason = null)
{
    /// <summary>Unticked items are skipped. Conflicts start unticked.</summary>
    public bool Included { get; set; } = Included;

    public ulong Bytes => Action switch
    {
        SyncAction.CopyToRight => Left?.Size ?? 0,
        SyncAction.CopyToLeft => Right?.Size ?? 0,
        _ => 0,
    };

    public bool IsChange => Action is not (SyncAction.Same or SyncAction.Conflict);
    public bool IsDelete => Action is SyncAction.DeleteLeft or SyncAction.DeleteRight;
}

public sealed record SyncPlan(List<SyncItem> Items, SyncOptions Options)
{
    public int Adds => Items.Count(i => i.Included && i.Reason == "new" && !i.IsDirectory);
    public int Updates => Items.Count(i => i.Included && i.IsChange && !i.IsDelete && i.Reason != "new" && !i.IsDirectory);
    public int Deletes => Items.Count(i => i.Included && i.IsDelete);
    public int Conflicts => Items.Count(i => i.Action == SyncAction.Conflict);
    public int Same => Items.Count(i => i.Action == SyncAction.Same);
    public ulong Bytes => Items.Where(i => i.Included).Aggregate(0UL, (a, i) => a + i.Bytes);
    public bool HasChanges => Items.Any(i => i.Included && i.IsChange);
}

public sealed record SyncResult(int Done, IReadOnlyList<BatchFailure> Failures);

public sealed class SyncException : Exception
{
    public SyncException() : base("Two-way sync can't delete items: Shellpane couldn't tell a deletion from a file that was never there.") { }
}

public static class SyncEngine
{
    // Compare

    public static async Task<SyncPlan> CompareAsync(IFileSystemOps left, string leftRoot, IFileSystemOps right, string rightRoot,
                                                    SyncOptions options, Action<int>? progress = null,
                                                    CancellationToken cancellation = default)
    {
        if (!options.IsValid) throw new SyncException();
        var items = new List<SyncItem>();
        var compared = new int[1];
        bool Wanted(FileEntry e) => options.Subfolders && !Excluded(e.Name, e.Name, options);
        await WalkAsync("", leftRoot, rightRoot, new ReadAhead(left, Wanted), new ReadAhead(right, Wanted), options, items, compared, progress, cancellation).ConfigureAwait(false);
        if (options.SkipEmptyFolders) items = DropEmptyFolderCreations(items);
        return new SyncPlan(items, options);
    }

    /// <summary>Unicode-normalised key: macOS (NFD) and Linux/Windows (usually NFC) spell "café" differently.</summary>
    internal static string Key(string name) => name.Normalize(NormalizationForm.FormC);

    internal static bool Excluded(string name, string relative, SyncOptions o)
    {
        if (!o.IncludeHidden && name.StartsWith('.')) return true;
        if (name.EndsWith(PartialFiles.Suffix)) return true;
        return o.Excludes.Any(p => Glob.Match(p, name) || Glob.Match(p, relative));
    }

    static async Task WalkAsync(string relative, string lPath, string rPath, ReadAhead left, ReadAhead right, SyncOptions o,
                                List<SyncItem> items, int[] compared, Action<int>? progress, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var lTask = left.ListAsync(lPath);
        var rTask = right.ListAsync(rPath);
        var lEntries = await lTask.ConfigureAwait(false);
        var rEntries = await rTask.ConfigureAwait(false);
        var lByKey = new Dictionary<string, FileEntry>();
        var rByKey = new Dictionary<string, FileEntry>();
        foreach (var e in lEntries) lByKey[Key(e.Name)] = e;
        foreach (var e in rEntries) rByKey[Key(e.Name)] = e;
        var keys = lByKey.Keys.Union(rByKey.Keys).OrderBy(k => k, StringComparer.Ordinal);

        foreach (var k in keys)
        {
            lByKey.TryGetValue(k, out var l);
            rByKey.TryGetValue(k, out var r);
            var name = (l ?? r)!.Name;
            var rel = relative.Length == 0 ? name : relative + "/" + name;
            if (Excluded(name, rel, o)) continue;
            compared[0]++;
            if (compared[0] % 50 == 0) progress?.Invoke(compared[0]);
            var lDir = l?.IsDirectory ?? false;
            var rDir = r?.IsDirectory ?? false;

            if (l != null && r != null)
            {
                if (lDir && rDir)
                {
                    if (o.Subfolders) await WalkAsync(rel, l.Path, r.Path, left, right, o, items, compared, progress, cancellation).ConfigureAwait(false);
                }
                else if (lDir != rDir)
                {
                    items.Add(new SyncItem(rel, lDir, l.Attributes, r.Attributes, SyncAction.Conflict, "", false,
                                           "A file on one side and a folder on the other"));
                }
                else
                {
                    items.Add(CompareFiles(rel, l.Attributes, r.Attributes, o));
                }
            }
            else if (l != null)
            {
                await OnlyOneSideAsync(rel, l, true, left, o, items, compared, cancellation).ConfigureAwait(false);
            }
            else if (r != null)
            {
                await OnlyOneSideAsync(rel, r, false, right, o, items, compared, cancellation).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Something exists on one side only: an add (towards the other side) or an orphan (to delete).</summary>
    static async Task OnlyOneSideAsync(string rel, FileEntry e, bool isLeft, ReadAhead ops, SyncOptions o, List<SyncItem> items,
                                       int[] compared, CancellationToken cancellation)
    {
        var isSource = o.Direction == SyncDirection.Both || (isLeft ? o.Direction == SyncDirection.LeftToRight : o.Direction == SyncDirection.RightToLeft);
        var isDir = e.IsDirectory;
        var l = isLeft ? e.Attributes : null;
        var r = isLeft ? null : e.Attributes;
        if (isSource)
        {
            if (!o.AddMissing) return;
            if (isDir)
            {
                if (!o.Subfolders) return;
                items.Add(new SyncItem(rel, true, l, r, isLeft ? SyncAction.CreateFolderRight : SyncAction.CreateFolderLeft, "new", true));
                foreach (var child in (await ops.ListAsync(e.Path).ConfigureAwait(false)).OrderBy(c => c.Name, StringComparer.Ordinal))
                {
                    cancellation.ThrowIfCancellationRequested();
                    var childRel = rel + "/" + child.Name;
                    if (Excluded(child.Name, childRel, o)) continue;
                    compared[0]++;
                    await OnlyOneSideAsync(childRel, child, isLeft, ops, o, items, compared, cancellation).ConfigureAwait(false);
                }
            }
            else
            {
                items.Add(new SyncItem(rel, false, l, r, isLeft ? SyncAction.CopyToRight : SyncAction.CopyToLeft, "new", true));
            }
        }
        else if (o.DeleteOrphans)
        {
            items.Add(new SyncItem(rel, isDir, l, r, isLeft ? SyncAction.DeleteLeft : SyncAction.DeleteRight, "not in source", true));
        }
    }

    internal static SyncItem CompareFiles(string rel, FileAttributes l, FileAttributes r, SyncOptions o)
    {
        long lt = l.ModificationTime ?? 0, rt = (long)(r.ModificationTime ?? 0) + o.TimeOffset;
        var leftNewer = lt - rt > o.Tolerance;
        var rightNewer = rt - lt > o.Tolerance;
        var sizeDiffers = l.Size != r.Size;
        var differs = o.UpdateBy switch
        {
            SyncUpdateBy.Date => leftNewer || rightNewer,
            SyncUpdateBy.Size => sizeDiffers,
            SyncUpdateBy.DateOrSize => leftNewer || rightNewer || sizeDiffers,
            _ => false,
        };
        SyncItem Item(SyncAction a, string reason, bool included = true, string? why = null) => new(rel, false, l, r, a, reason, included, why);
        if (!differs) return Item(SyncAction.Same, "", false);
        var why = leftNewer || rightNewer ? "newer" : "different size";
        return o.Direction switch
        {
            SyncDirection.LeftToRight => rightNewer ? Item(SyncAction.Conflict, "", false, "The copy on the right is newer") : Item(SyncAction.CopyToRight, why),
            SyncDirection.RightToLeft => leftNewer ? Item(SyncAction.Conflict, "", false, "The copy on the left is newer") : Item(SyncAction.CopyToLeft, why),
            _ => leftNewer ? Item(SyncAction.CopyToRight, "newer")
                : rightNewer ? Item(SyncAction.CopyToLeft, "newer")
                : Item(SyncAction.Conflict, "", false, "Changed on both sides at the same time"),
        };
    }

    /// <summary>Drops "create folder" items for folders that would end up with no files.</summary>
    internal static List<SyncItem> DropEmptyFolderCreations(List<SyncItem> items)
    {
        // Every folder that has a file to copy somewhere below it.
        var needed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var i in items.Where(i => i.Action is SyncAction.CopyToRight or SyncAction.CopyToLeft))
        {
            for (var slash = i.RelativePath.LastIndexOf('/'); slash > 0; slash = i.RelativePath.LastIndexOf('/', slash - 1))
                if (!needed.Add(i.RelativePath[..slash])) break;
        }
        return items.Where(i => i.Action is not (SyncAction.CreateFolderRight or SyncAction.CreateFolderLeft) ||
                                needed.Contains(i.RelativePath)).ToList();
    }

    /// <summary>A relative "a/b/c" path under a root, in that filesystem's spelling.</summary>
    static string Under(IFileSystemOps ops, string root, string rel) =>
        rel.Split('/').Aggregate(root, ops.Join);

    // Execute

    /// <summary>
    /// Runs the ticked items: folders first (parents before children), then files (Parallel at a time),
    /// then deletions (deepest first). Keeps going past single failures and reports them.
    /// </summary>
    public static async Task<SyncResult> ExecuteAsync(SyncPlan plan, IFileSystemOps left, string leftRoot, IFileSystemOps right,
                                                      string rightRoot, int parallel = 3,
                                                      Action<int, int, string>? progress = null, CancellationToken cancellation = default)
    {
        var todo = plan.Items.Where(i => i.Included && i.IsChange).ToList();
        var total = todo.Count;
        var done = 0;
        var failures = new List<BatchFailure>();
        var gate = new object();
        void Record(string rel, Exception? error)
        {
            int n;
            lock (gate)
            {
                n = ++done;
                if (error != null) failures.Add(new BatchFailure(rel, error.Message));
            }
            progress?.Invoke(n, total, rel);
        }
        SyncResult Result()
        {
            lock (gate) return new SyncResult(done, failures.ToList());
        }

        // 1. folders
        foreach (var item in todo.Where(i => i.Action is SyncAction.CreateFolderRight or SyncAction.CreateFolderLeft).OrderBy(i => i.RelativePath.Length))
        {
            if (cancellation.IsCancellationRequested) return Result();
            var (ops, p) = item.Action == SyncAction.CreateFolderRight
                ? (right, Under(right, rightRoot, item.RelativePath)) : (left, Under(left, leftRoot, item.RelativePath));
            try
            {
                if (await ops.LstatAsync(p).ConfigureAwait(false) == null) await ops.MkdirAsync(p).ConfigureAwait(false);
                Record(item.RelativePath, null);
            }
            catch (Exception e) { Record(item.RelativePath, e); }
        }

        // 2. files
        var copies = new Queue<SyncItem>(todo.Where(i => i.Action is SyncAction.CopyToRight or SyncAction.CopyToLeft));
        var running = new List<Task>();
        while (copies.Count > 0 || running.Count > 0)
        {
            while (running.Count < Math.Max(1, parallel) && copies.Count > 0 && !cancellation.IsCancellationRequested)
            {
                var item = copies.Dequeue();
                running.Add(Task.Run(async () =>
                {
                    var toRight = item.Action == SyncAction.CopyToRight;
                    var (from, to) = toRight ? (left, right) : (right, left);
                    var src = Under(from, toRight ? leftRoot : rightRoot, item.RelativePath);
                    var dst = Under(to, toRight ? rightRoot : leftRoot, item.RelativePath);
                    var attrs = (toRight ? item.Left : item.Right) ?? new FileAttributes();
                    var entry = new FileEntry(from.LastComponent(src), src, attrs);
                    try
                    {
                        await TransferFile.CopyAsync(entry, from, to, dst, cancellation: cancellation).ConfigureAwait(false);
                        Record(item.RelativePath, null);
                    }
                    catch (Exception e) { Record(item.RelativePath, e); }
                }));
            }
            if (running.Count == 0) break;
            var finished = await Task.WhenAny(running).ConfigureAwait(false);
            running.Remove(finished);
        }

        // 3. deletions, deepest first
        foreach (var item in todo.Where(i => i.IsDelete).OrderByDescending(i => i.RelativePath.Length))
        {
            if (cancellation.IsCancellationRequested) return Result();
            var (ops, p) = item.Action == SyncAction.DeleteRight
                ? (right, Under(right, rightRoot, item.RelativePath)) : (left, Under(left, leftRoot, item.RelativePath));
            try
            {
                await Tree.DeleteAsync(p, ops, cancellation).ConfigureAwait(false);
                Record(item.RelativePath, null);
            }
            catch (Exception e) { Record(item.RelativePath, e); }
        }
        return Result();
    }
}
