using Shellpane.Core.Sftp;

namespace Shellpane.Core.Transfer;

/// <summary>What's in one or more folders, counted all the way down.</summary>
public readonly record struct FolderSize(ulong Bytes, long Files, long Folders, long Unreadable);

public static class FolderSizes
{
    /// <summary>
    /// Adds up everything in these folders, several listings at a time. Links aren't followed, and a folder that can't be read is
    /// counted as such rather than stopping the rest. <paramref name="soFar"/> is called as it goes, from any thread.
    /// </summary>
    public static async Task<FolderSize> MeasureAsync(IEnumerable<string> folders, IFileSystemOps ops, Action<FolderSize>? soFar = null, CancellationToken cancellation = default)
    {
        const int atOnce = 6;
        var waiting = new Stack<string>(folders);
        var reading = new List<Task<(List<FileEntry>? Entries, bool Failed)>>();
        ulong bytes = 0;
        long files = 0, inside = 0, unreadable = 0;
        async Task<(List<FileEntry>?, bool)> List(string path)
        {
            try { return (await ops.ListAsync(path).ConfigureAwait(false), false); }
            catch (SftpConnectionClosedException) { throw; }
            catch (OperationCanceledException) { throw; }
            catch { return (null, true); }
        }
        while (waiting.Count > 0 || reading.Count > 0)
        {
            cancellation.ThrowIfCancellationRequested();
            while (reading.Count < atOnce && waiting.TryPop(out var next)) reading.Add(Task.Run(() => List(next), cancellation));
            var done = await Task.WhenAny(reading).ConfigureAwait(false);
            reading.Remove(done);
            var (entries, failed) = await done.ConfigureAwait(false);
            if (failed) unreadable++;
            foreach (var e in entries ?? [])
            {
                if (e.Attributes.FileType == FileType.Directory && !e.IsLink()) { inside++; waiting.Push(e.Path); }
                else { files++; bytes += e.Attributes.Size ?? 0; }
            }
            soFar?.Invoke(new FolderSize(bytes, files, inside, unreadable));
        }
        return new FolderSize(bytes, files, inside, unreadable);
    }

    static bool IsLink(this FileEntry e) => e.Attributes.FileType == FileType.Symlink;
}
