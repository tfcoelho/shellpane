using Shellpane.Core.Sftp;

namespace Shellpane.Core.Transfer;

/// <summary>What to look for, and how far.</summary>
public sealed record SearchOptions
{
    /// <summary>Part of a name ("report"), or a pattern with * and ? ("*.log", "IMG_????.jpg"). Case doesn't matter.</summary>
    public string Query { get; init; } = "";
    public bool IncludeHidden { get; init; }
    /// <summary>How deep below the starting folder to look. 0 = only that folder.</summary>
    public int MaxDepth { get; init; } = 32;
    /// <summary>Stops after this many matches, so a search of a whole disk stays usable.</summary>
    public int MaxResults { get; init; } = 5000;
}

/// <summary>A match, with where it was found relative to the starting folder ("src/app", "" for the folder itself).</summary>
public sealed record SearchHit(FileEntry Entry, string RelativeFolder);

public sealed record SearchSummary(int Found, int FoldersSearched, bool Truncated, IReadOnlyList<string> Unreadable);

/// <summary>
/// Ctrl+F: finds files and folders by name below a folder, on this PC or a server. Walks breadth first, so nearby matches
/// come first; doesn't follow links to folders (they can loop); keeps going past folders it can't read. Several folders
/// are read at once, and looked at in the same order as if they weren't.
/// </summary>
public static class FileSearch
{
    public static bool Matches(string name, string query)
    {
        var q = query.Trim();
        if (q.Length == 0) return false;
        if (q.AsSpan().IndexOfAny('*', '?', '[') >= 0) return Glob.Match(q.ToLowerInvariant(), name.ToLowerInvariant());
        return name.Contains(q, StringComparison.CurrentCultureIgnoreCase);
    }

    public static async Task<SearchSummary> RunAsync(IFileSystemOps ops, string root, SearchOptions options, Action<IReadOnlyList<SearchHit>> found,
                                                     Action<string>? progress = null, CancellationToken cancellation = default)
    {
        var queue = new Queue<(string Path, string Relative, int Depth)>();
        queue.Enqueue((root, "", 0));
        int count = 0, folders = 0;
        var unreadable = new List<string>();
        var reading = new Queue<(string Path, string Relative, int Depth, Task<(List<FileEntry>? Entries, Exception? Error)> Listing)>();
        while (queue.Count > 0 || reading.Count > 0)
        {
            cancellation.ThrowIfCancellationRequested();
            while (reading.Count < AtOnce && queue.TryDequeue(out var next)) reading.Enqueue((next.Path, next.Relative, next.Depth, ReadAsync(ops, next.Path)));
            var (path, relative, depth, listing) = reading.Dequeue();
            var (entries, error) = await listing.ConfigureAwait(false);
            if (error is SftpConnectionClosedException) throw error;
            if (entries == null) { if (unreadable.Count < 100) unreadable.Add(path); continue; }
            folders++;
            progress?.Invoke(relative);
            var hits = new List<SearchHit>();
            foreach (var e in entries.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (!options.IncludeHidden && e.IsHidden) continue;
                if (e.Name.EndsWith(PartialFiles.Suffix)) continue;
                if (Matches(e.Name, options.Query))
                {
                    hits.Add(new SearchHit(e, relative));
                    if (++count >= options.MaxResults) break;
                }
                // Real folders only: a link to a folder can point back up the tree.
                if (e.Attributes.FileType == FileType.Directory && depth < options.MaxDepth)
                    queue.Enqueue((e.Path, relative.Length == 0 ? e.Name : relative + "/" + e.Name, depth + 1));
            }
            if (hits.Count > 0) found(hits);
            if (count >= options.MaxResults) return new SearchSummary(count, folders, true, unreadable);
        }
        return new SearchSummary(count, folders, false, unreadable);
    }

    static readonly int AtOnce = Math.Clamp(Environment.ProcessorCount, 2, 8);

    /// <summary>Never throws: a search that stops early leaves listings behind that nobody waits for.</summary>
    static async Task<(List<FileEntry>?, Exception?)> ReadAsync(IFileSystemOps ops, string path)
    {
        try { return (await ops.ListAsync(path).ConfigureAwait(false), null); }
        catch (Exception e) { return (null, e); }
    }
}
