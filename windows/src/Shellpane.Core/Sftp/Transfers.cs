using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Shellpane.Core.Sftp;

/// <summary>Called with bytes done so far and the total when known.</summary>
public delegate void ProgressHandler(ulong bytesDone, ulong? bytesTotal);

/// <summary>Called with each chunk's size before more is requested. Bandwidth limits wait here; pause waits here.</summary>
public delegate Task Throttle(int bytes, CancellationToken cancellation);

public static class PartialFiles
{
    /// <summary>
    /// Suffix for files being transferred. They become the real name only when complete,
    /// so a half-finished transfer never looks like a finished one.
    /// </summary>
    public const string Suffix = ".shellpane-part";

    /// <summary>
    /// The temporary name used while <paramref name="name"/> is being transferred. Stays within the 255-byte name limit:
    /// a long name is shortened (on a character boundary) and tagged with a short hash so it stays unique.
    /// </summary>
    public static string NameFor(string name)
    {
        var plain = name + Suffix;
        if (Encoding.UTF8.GetByteCount(plain) <= 255) return plain;
        uint hash = 2_166_136_261;  // FNV-1a
        foreach (var b in Encoding.UTF8.GetBytes(name)) hash = unchecked((hash ^ b) * 16_777_619);
        var tag = "~" + hash.ToString("x8");
        var budget = 255 - Encoding.UTF8.GetByteCount(Suffix) - Encoding.UTF8.GetByteCount(tag);
        var stem = new StringBuilder();
        var used = 0;
        var e = System.Globalization.StringInfo.GetTextElementEnumerator(name);
        while (e.MoveNext())
        {
            var ch = (string)e.Current;
            var n = Encoding.UTF8.GetByteCount(ch);
            if (used + n > budget) break;
            stem.Append(ch);
            used += n;
        }
        return stem + tag + Suffix;
    }
}

public sealed partial class SftpClient
{
    /// <summary>
    /// Downloads with up to <see cref="PipelineDepth"/> reads in flight. Writes to "&lt;dest&gt;.shellpane-part",
    /// then moves it over <paramref name="localPath"/> and copies the remote modification time.
    /// </summary>
    public async Task DownloadAsync(string remotePath, string localPath, ProgressHandler? progress = null,
                                    Throttle? throttle = null, CancellationToken cancellation = default)
    {
        var handle = await OpenAsync(remotePath, OpenFlags.Read).ConfigureAwait(false);
        var dir = Path.GetDirectoryName(localPath) ?? ".";
        var partPath = Path.Combine(dir, PartialFiles.NameFor(Path.GetFileName(localPath)));
        SafeFileHandle? file = null;
        try
        {
            var attrs = await FstatAsync(handle).ConfigureAwait(false);
            var total = attrs.Size;
            file = File.OpenHandle(partPath, FileMode.Create, FileAccess.Write, FileShare.None, FileOptions.Asynchronous);
            ulong done = 0;
            progress?.Invoke(0, total);

            var inFlight = new List<Task<(ulong Offset, uint Asked, byte[]? Data)>>();
            ulong next = 0;
            ulong? eofAt = null;
            const uint chunk = ChunkSize;
            ulong? Limit() => (total, eofAt) switch
            {
                (ulong t, ulong e) => Math.Min(t, e),
                (ulong t, null) => t,
                (null, ulong e) => e,
                _ => null,
            };
            Task<(ulong, uint, byte[]?)> Read(ulong offset, uint length) =>
                ReadAsync(handle, offset, length).ContinueWith(t => (offset, length, t.Result), TaskContinuationOptions.ExecuteSynchronously);

            void Fill()
            {
                while (inFlight.Count < PipelineDepth && (Limit() is not ulong l || next < l))
                {
                    inFlight.Add(Read(next, chunk));
                    next += chunk;
                }
            }

            Fill();
            while (inFlight.Count > 0)
            {
                var finished = await Task.WhenAny(inFlight).ConfigureAwait(false);
                inFlight.Remove(finished);
                cancellation.ThrowIfCancellationRequested();
                var (offset, asked, data) = await finished.ConfigureAwait(false);
                if (data is { Length: > 0 })
                {
                    await RandomAccess.WriteAsync(file, data, (long)offset, cancellation).ConfigureAwait(false);
                    done += (ulong)data.Length;
                    progress?.Invoke(done, total);
                    if (throttle != null) await throttle(data.Length, cancellation).ConfigureAwait(false);
                    if (data.Length < asked)
                    {
                        // Short read: ask for the rest of this chunk.
                        var rest = offset + (ulong)data.Length;
                        inFlight.Add(Read(rest, asked - (uint)data.Length));
                    }
                }
                else
                {
                    eofAt = Math.Min(eofAt ?? offset, offset);
                }
                Fill();
            }
            try { await CloseAsync(handle).ConfigureAwait(false); } catch { }
            RandomAccess.SetLength(file, (long)done);
            file.Dispose();
            file = null;

            File.Move(partPath, localPath, overwrite: true);
            if (attrs.ModificationDate is DateTimeOffset date)
            {
                try { File.SetLastWriteTimeUtc(localPath, date.UtcDateTime); } catch { }
            }
        }
        catch
        {
            file?.Dispose();
            try { await CloseAsync(handle).ConfigureAwait(false); } catch { }
            try { File.Delete(partPath); } catch { }
            throw;
        }
    }

    /// <summary>
    /// Uploads with up to <see cref="PipelineDepth"/> writes in flight to "&lt;dest&gt;.shellpane-part", then renames it
    /// over <paramref name="remotePath"/> and copies the local modification time.
    /// </summary>
    public async Task UploadAsync(string localPath, string remotePath, ProgressHandler? progress = null,
                                  Throttle? throttle = null, CancellationToken cancellation = default,
                                  uint? permissions = null)
    {
        var info = new FileInfo(localPath);
        var total = (ulong)info.Length;
        var modified = info.LastWriteTimeUtc;
        var partPath = RemotePath.Join(RemotePath.Parent(remotePath), PartialFiles.NameFor(RemotePath.LastComponent(remotePath)));
        uint? mode = permissions;
        if (mode == null && !OperatingSystem.IsWindows())
        {
            try { mode = (uint)File.GetUnixFileMode(localPath) & 0x1FF; } catch { }
        }
        await using var file = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                                              1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var handle = await OpenAsync(partPath, OpenFlags.Write | OpenFlags.Create | OpenFlags.Truncate,
                                     new FileAttributes { Permissions = mode }).ConfigureAwait(false);
        try
        {
            ulong done = 0;
            ulong offset = 0;
            progress?.Invoke(0, total);
            var inFlight = new List<Task<int>>();
            var eof = false;
            while (true)
            {
                while (!eof && inFlight.Count < PipelineDepth)
                {
                    var buffer = new byte[ChunkSize];
                    var n = await ReadFully(file, buffer, cancellation).ConfigureAwait(false);
                    if (n == 0) { eof = true; break; }
                    var o = offset;
                    var slice = buffer.AsMemory(0, n);
                    inFlight.Add(WriteAsync(handle, o, slice).ContinueWith(t => { t.GetAwaiter().GetResult(); return n; },
                                                                         TaskContinuationOptions.ExecuteSynchronously));
                    offset += (ulong)n;
                }
                if (inFlight.Count == 0) break;
                var finished = await Task.WhenAny(inFlight).ConfigureAwait(false);
                inFlight.Remove(finished);
                var written = await finished.ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
                done += (ulong)written;
                progress?.Invoke(done, total);
                if (throttle != null) await throttle(written, cancellation).ConfigureAwait(false);
            }
            await CloseAsync(handle).ConfigureAwait(false);
            await PosixRenameAsync(partPath, remotePath).ConfigureAwait(false);
            var t = (uint)Math.Clamp(new DateTimeOffset(modified).ToUnixTimeSeconds(), 0, uint.MaxValue);
            try { await SetstatAsync(remotePath, new FileAttributes { AccessTime = t, ModificationTime = t }).ConfigureAwait(false); } catch { }
        }
        catch
        {
            try { await CloseAsync(handle).ConfigureAwait(false); } catch { }
            try { await RemoveAsync(partPath).ConfigureAwait(false); } catch { }
            throw;
        }
    }

    static async Task<int> ReadFully(Stream stream, byte[] buffer, CancellationToken cancellation)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(total), cancellation).ConfigureAwait(false);
            if (n == 0) break;
            total += n;
        }
        return total;
    }
}
