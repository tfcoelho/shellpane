using System.Runtime.InteropServices;
using Shellpane.Core.Sftp;
using IOFileAttributes = System.IO.FileAttributes;

namespace Shellpane.Core.Transfer;

/// <summary>The operations a transfer or a file command needs, on either side. Local and remote look the same to callers.</summary>
public interface IFileSystemOps
{
    bool IsRemote { get; }
    /// <summary>Identifies the filesystem: two ops with the same id can rename between each other (a cheap move).</summary>
    string Identity { get; }
    Task<List<FileEntry>> ListAsync(string path);
    /// <summary>null when nothing is there. Does not follow symlinks.</summary>
    Task<FileAttributes?> LstatAsync(string path);
    Task MkdirAsync(string path);
    Task RemoveFileAsync(string path);
    Task RemoveDirectoryAsync(string path);
    Task RenameAsync(string from, string to);
    Task SetModificationTimeAsync(string path, uint time);

    /// <summary>Paths in this filesystem's own spelling: "/" on a server, "\" on Windows.</summary>
    string Join(string dir, string name);
    string Parent(string path);
    string LastComponent(string path);
}

/// <summary>This PC. Paths are native: "C:\Users\me". On Windows the empty path "" is "This PC", listing the drives.</summary>
public sealed class LocalOps : IFileSystemOps
{
    public static readonly LocalOps Shared = new();

    public bool IsRemote => false;
    public string Identity => "local";

    /// <summary>The top of this PC: the drive list on Windows, "/" elsewhere.</summary>
    public static string Root => OperatingSystem.IsWindows() ? "" : "/";

    public string Join(string dir, string name) => dir.Length == 0 ? name : Path.Combine(dir, name);

    public string Parent(string path)
    {
        if (path.Length == 0) return "";
        var trimmed = Path.TrimEndingDirectorySeparator(path);
        var parent = Path.GetDirectoryName(trimmed);
        if (parent == null) return Root;  // a drive root goes up to This PC
        return parent;
    }

    public string LastComponent(string path)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(path);
        var name = Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(name) ? path : name;
    }

    public Task<List<FileEntry>> ListAsync(string path) => Task.Run(() => List(path));

    List<FileEntry> List(string path)
    {
        if (path.Length == 0 && OperatingSystem.IsWindows())
        {
            return DriveInfo.GetDrives().Select(d => new FileEntry(DriveLabel(d), d.RootDirectory.FullName,
                new FileAttributes { Permissions = 0x4000 | 0x1ED, Size = DriveSize(d) })).ToList();
        }
        var dir = new DirectoryInfo(path);
        if (!dir.Exists) throw new DirectoryNotFoundException($"“{LastComponent(path)}” doesn't exist.");
        var result = new List<FileEntry>();
        foreach (var info in dir.EnumerateFileSystemInfos("*", new EnumerationOptions
                 { IgnoreInaccessible = true, AttributesToSkip = 0, ReturnSpecialDirectories = false }))
        {
            result.Add(Entry(info));
        }
        return result;
    }

    /// <summary>
    /// A drive's name as Explorer shows it. A network drive is never asked (its server may be away, and Windows would
    /// wait for it): it's just "Network Drive (Z:)".
    /// </summary>
    static string DriveLabel(DriveInfo d)
    {
        var letter = d.Name.TrimEnd('\\');
        try
        {
            if (d.DriveType == DriveType.Network) return $"Network Drive ({letter})";
            var kind = d.DriveType switch { DriveType.Removable => "USB Drive", DriveType.CDRom => "DVD Drive", _ => "Local Disk" };
            return d.IsReady && !string.IsNullOrEmpty(d.VolumeLabel) ? $"{d.VolumeLabel} ({letter})" : $"{kind} ({letter})";
        }
        catch { return letter; }
    }

    static ulong? DriveSize(DriveInfo d)
    {
        try { return d.DriveType != DriveType.Network && d.IsReady ? (ulong)d.TotalSize : null; }
        catch { return null; }
    }

    public static FileEntry Entry(FileSystemInfo info)
    {
        var attrs = Attributes(info);
        FileType? target = null;
        if (attrs.FileType == FileType.Symlink)
        {
            try
            {
                var resolved = info.ResolveLinkTarget(true);
                if (resolved != null && resolved.Exists) target = resolved is DirectoryInfo ? FileType.Directory : FileType.Regular;
            }
            catch { }
        }
        var hidden = OperatingSystem.IsWindows() && (info.Attributes & IOFileAttributes.Hidden) != 0;
        return new FileEntry(info.Name, info.FullName, attrs, targetType: target) { HiddenByAttribute = hidden };
    }

    public static FileAttributes Attributes(FileSystemInfo info)
    {
        uint type;
        // LinkTarget opens the item (and, on a network drive, asks the server); only reparse points can be links, and the
        // listing already says which those are.
        if ((info.Attributes & IOFileAttributes.ReparsePoint) != 0 && info.LinkTarget != null) type = 0xA000;
        else if (info is DirectoryInfo) type = 0x4000;
        else type = 0x8000;
        uint perms;
        if (OperatingSystem.IsWindows())
        {
            var readOnly = (info.Attributes & IOFileAttributes.ReadOnly) != 0 && info is FileInfo;
            perms = type == 0x4000 ? 0x1ED : (readOnly ? 0x124u : 0x1A4u);  // 755, 444, 644
        }
        else
        {
            perms = (uint)info.UnixFileMode & 0xFFF;
        }
        var mtime = info.LastWriteTimeUtc;
        return new FileAttributes
        {
            Size = info is FileInfo f ? SafeLength(f) : null,
            Permissions = type | perms,
            ModificationTime = ToUnix(mtime),
        };
    }

    static ulong? SafeLength(FileInfo f)
    {
        try { return (ulong)f.Length; } catch { return null; }
    }

    public static uint ToUnix(DateTime utc) => (uint)Math.Clamp(new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeSeconds(), 0, uint.MaxValue);

    public Task<FileAttributes?> LstatAsync(string path) => Task.FromResult(Lstat(path));

    public static FileAttributes? Lstat(string path)
    {
        if (path.Length == 0) return new FileAttributes { Permissions = 0x4000 | 0x1ED };
        FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
        if (!info.Exists && info.LinkTarget == null) return null;
        return Attributes(info);
    }

    public Task MkdirAsync(string path)
    {
        if (Directory.Exists(path) || File.Exists(path)) throw new IOException($"“{LastComponent(path)}” already exists.");
        Directory.CreateDirectory(path);
        return Task.CompletedTask;
    }

    public Task RemoveFileAsync(string path)
    {
        if (Directory.Exists(path) && new DirectoryInfo(path).LinkTarget != null)
        {
            Directory.Delete(path, false);  // a link to a folder: removes the link, not what it points to
            return Task.CompletedTask;
        }
        var info = new FileInfo(path);
        if ((info.Attributes & IOFileAttributes.ReadOnly) != 0) info.Attributes &= ~IOFileAttributes.ReadOnly;
        File.Delete(path);
        return Task.CompletedTask;
    }

    public Task RemoveDirectoryAsync(string path)
    {
        Directory.Delete(path, false);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Refuses to replace another item. Windows disks ignore case, so "a.txt" → "A.txt" finds "itself" at the new name;
    /// that's the same file, so the case-only rename is allowed.
    /// </summary>
    public Task RenameAsync(string from, string to)
    {
        var exists = File.Exists(to) || Directory.Exists(to);
        var sameItem = string.Equals(Path.GetFullPath(from), Path.GetFullPath(to), StringComparison.OrdinalIgnoreCase);
        if (exists && !sameItem) throw new IOException($"“{LastComponent(to)}” already exists.");
        if (Directory.Exists(from)) Directory.Move(from, to); else File.Move(from, to);
        return Task.CompletedTask;
    }

    public Task SetModificationTimeAsync(string path, uint time)
    {
        var date = DateTimeOffset.FromUnixTimeSeconds(time).UtcDateTime;
        if (Directory.Exists(path)) Directory.SetLastWriteTimeUtc(path, date); else File.SetLastWriteTimeUtc(path, date);
        return Task.CompletedTask;
    }

    /// <summary>Local deletes go to the Recycle Bin, so they can be undone in Explorer. False where there is none.</summary>
    public static bool Trash(IReadOnlyList<string> paths)
    {
        if (!OperatingSystem.IsWindows() || paths.Count == 0) return false;
        var op = new ShFileOpStruct
        {
            wFunc = FO_DELETE,
            pFrom = string.Join('\0', paths.Select(Path.GetFullPath)) + "\0\0",
            fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_NOERRORUI | FOF_SILENT,
        };
        var rc = SHFileOperation(ref op);
        if (rc != 0) throw new IOException($"Windows couldn't move the items to the Recycle Bin (error {rc}).");
        return !op.fAnyOperationsAborted;
    }

    const uint FO_DELETE = 3;
    const ushort FOF_SILENT = 0x0004, FOF_NOCONFIRMATION = 0x0010, FOF_ALLOWUNDO = 0x0040, FOF_NOERRORUI = 0x0400;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct ShFileOpStruct
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHFileOperation(ref ShFileOpStruct op);
}

/// <summary>
/// Lists folders ahead of a walk down a tree: once a folder is listed, the folders in it are asked for in the background,
/// a few at a time, so the walk finds them ready. On a server that saves most of the waiting. For one walk by one caller.
/// </summary>
/// <param name="wanted">Which folders the walk will go into; the others aren't read.</param>
internal sealed class ReadAhead(IFileSystemOps ops, Func<FileEntry, bool>? wanted = null)
{
    const int AtOnce = 8;
    /// <summary>Listings held for the walk at most: a folder with thousands of folders isn't all read in advance.</summary>
    const int Held = 256;
    readonly SemaphoreSlim _slots = new(AtOnce, AtOnce);
    readonly Dictionary<string, Task<List<FileEntry>>> _ahead = new();

    public async Task<List<FileEntry>> ListAsync(string path)
    {
        var entries = await (_ahead.Remove(path, out var ready) ? ready : ops.ListAsync(path)).ConfigureAwait(false);
        foreach (var e in entries)
        {
            if (_ahead.Count >= Held) break;
            if (e.Attributes.FileType != FileType.Directory || wanted?.Invoke(e) == false) continue;
            _ahead.TryAdd(e.Path, Ahead(e.Path));
        }
        return entries;
    }

    Task<List<FileEntry>> Ahead(string path)
    {
        var listing = Run();
        // The walk may stop, or skip this folder: its error is then nobody's.
        _ = listing.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        return listing;

        async Task<List<FileEntry>> Run()
        {
            await _slots.WaitAsync().ConfigureAwait(false);
            try { return await ops.ListAsync(path).ConfigureAwait(false); }
            finally { _slots.Release(); }
        }
    }
}

public sealed class RemoteOps : IFileSystemOps
{
    /// <param name="identity">Something stable per server session, e.g. the favorite id.</param>
    public RemoteOps(SftpClient client, string identity)
    {
        Client = client;
        Identity = "remote:" + identity;
    }

    public SftpClient Client { get; }
    public string Identity { get; }
    public bool IsRemote => true;

    public string Join(string dir, string name) => RemotePath.Join(dir, name);
    public string Parent(string path) => RemotePath.Parent(path);
    public string LastComponent(string path) => RemotePath.LastComponent(path);

    public Task<List<FileEntry>> ListAsync(string path) => Client.ListAsync(path);

    public async Task<FileAttributes?> LstatAsync(string path)
    {
        try { return await Client.LstatAsync(path).ConfigureAwait(false); }
        catch (SftpStatusException e) when (e.Code == StatusCode.NoSuchFile) { return null; }
    }

    public Task MkdirAsync(string path) => Client.MkdirAsync(path);
    public Task RemoveFileAsync(string path) => Client.RemoveAsync(path);
    public Task RemoveDirectoryAsync(string path) => Client.RmdirAsync(path);

    public Task SetModificationTimeAsync(string path, uint time) =>
        Client.SetstatAsync(path, new FileAttributes { AccessTime = time, ModificationTime = time });

    /// <summary>
    /// SFTP v3 rename refuses to overwrite, which is what a rename should do. The exception is a case-only rename on a
    /// case-insensitive server: it fails as "exists" although it's the same file. If no entry spelled exactly like the
    /// new name is in the folder, it is the same file: use the atomic rename.
    /// </summary>
    public async Task RenameAsync(string from, string to)
    {
        try
        {
            await Client.RenameAsync(from, to).ConfigureAwait(false);
        }
        catch (SftpStatusException)
        {
            var fromName = RemotePath.LastComponent(from);
            var toName = RemotePath.LastComponent(to);
            if (RemotePath.Parent(from) != RemotePath.Parent(to) || fromName == toName ||
                !string.Equals(fromName, toName, StringComparison.OrdinalIgnoreCase)) throw;
            var names = (await Client.ListAsync(RemotePath.Parent(from)).ConfigureAwait(false)).Select(e => e.Name);
            if (names.Contains(toName)) throw;
            await Client.PosixRenameAsync(from, to).ConfigureAwait(false);
        }
    }
}

public static class FileNames
{
    /// <summary>A name from a server, for a file on this PC: what Windows doesn't take in a name becomes "_".</summary>
    public static string LocalSafe(string name)
    {
        const string bad = "<>:\"/\\|?*";
        var safe = string.Concat(name.Select(c => c < ' ' || bad.Contains(c) ? '_' : c)).TrimEnd('.', ' ');
        return safe.Length > 0 ? safe : "_";
    }

    /// <summary>"report.pdf" taken → "report 2.pdf", "report 3.pdf"… Folders and dotfiles keep their whole name as the stem.</summary>
    public static async Task<string> UniqueNameAsync(string name, Func<string, Task<bool>> isTaken)
    {
        if (!await isTaken(name).ConfigureAwait(false)) return name;
        var dot = name.LastIndexOf('.');
        var ext = dot > 0 && dot < name.Length - 1 ? name[(dot + 1)..] : "";
        var stem = ext.Length == 0 ? name : name[..dot];
        for (var n = 2; ; n++)
        {
            var candidate = ext.Length == 0 ? $"{stem} {n}" : $"{stem} {n}.{ext}";
            if (!await isTaken(candidate).ConfigureAwait(false)) return candidate;
        }
    }

    static readonly string[] ReservedWindowsNames =
        ["CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
         "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"];

    /// <summary>Names a person can type that a filesystem won't take. <paramref name="local"/> adds Windows' own rules.</summary>
    public static string? ValidationError(string name, bool local = false)
    {
        var trimmed = name.Trim();
        if (trimmed.Length == 0) return "A name can't be empty.";
        if (trimmed is "." or "..") return $"“{trimmed}” is reserved.";
        if (name.Contains('/')) return "Names can't contain “/”.";
        if (name.Contains('\0')) return "Names can't contain that character.";
        if (local && OperatingSystem.IsWindows())
        {
            var bad = name.IndexOfAny(['\\', ':', '*', '?', '"', '<', '>', '|']);
            if (bad >= 0) return $"Names on Windows can't contain “{name[bad]}”.";
            if (name.EndsWith(' ') || name.EndsWith('.')) return "Names on Windows can't end with a space or a dot.";
            var stem = name.Split('.')[0].ToUpperInvariant();
            if (ReservedWindowsNames.Contains(stem)) return $"“{name}” is reserved by Windows.";
        }
        return null;
    }
}

/// <summary>fnmatch(3) with no flags: "*" and "?" match any character, "/" included; "[...]" sets.</summary>
public static class Glob
{
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, System.Text.RegularExpressions.Regex?> Known = new();

    public static bool Match(string pattern, string text)
    {
        // A search or a sync tries the same few patterns on every name: translate each pattern once.
        if (!Known.TryGetValue(pattern, out var regex))
        {
            if (Known.Count >= 200) Known.Clear();
            Known[pattern] = regex = Translate(pattern);
        }
        return regex?.IsMatch(text) ?? false;
    }

    /// <summary>null when the pattern isn't valid (it then matches nothing).</summary>
    static System.Text.RegularExpressions.Regex? Translate(string pattern)
    {
        var regex = new System.Text.StringBuilder("^");
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            switch (c)
            {
                case '*': regex.Append(".*"); break;
                case '?': regex.Append('.'); break;
                case '[':
                    var close = pattern.IndexOf(']', i + 2);
                    if (close < 0) { regex.Append("\\["); break; }
                    var set = pattern[(i + 1)..close];
                    if (set.StartsWith('!')) set = "^" + set[1..];
                    regex.Append('[').Append(set.Replace("\\", "\\\\")).Append(']');
                    i = close;
                    break;
                case '\\' when i + 1 < pattern.Length:
                    regex.Append(System.Text.RegularExpressions.Regex.Escape(pattern[++i].ToString()));
                    break;
                default:
                    regex.Append(System.Text.RegularExpressions.Regex.Escape(c.ToString()));
                    break;
            }
        }
        regex.Append('$');
        try { return new(regex.ToString(), System.Text.RegularExpressions.RegexOptions.Singleline); }
        catch (ArgumentException) { return null; }
    }
}
