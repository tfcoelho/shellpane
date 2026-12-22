using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Shellpane.App.Services;

/// <summary>
/// Windows' own icons and type names, the ones File Explorer shows: per file type ("Text Document"), per file where the file
/// carries its own (programs, shortcuts), and for special folders, drives and network drives. Elsewhere (tests on Linux)
/// everything is null and the app falls back to its vector icons.
/// Asking Windows can be slow (it may load another program's icon handler, or read the file), so what a list needs is
/// asked for on a background thread (Prepare), and the UI thread turns the pixels into bitmaps.
/// </summary>
public static partial class ShellIcons
{
    public static bool Available { get; } = OperatingSystem.IsWindows();

    static readonly Dictionary<string, Bitmap?> IconCache = new(StringComparer.OrdinalIgnoreCase);
    static readonly ConcurrentDictionary<string, string?> TypeCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>An icon as Windows drew it, not yet a bitmap: those are made on the UI thread, once Avalonia is up.</summary>
    sealed record Pixels(byte[] Bgra, int Width, int Height);

    /// <summary>Icons read in the background and not shown yet.</summary>
    static readonly ConcurrentDictionary<string, Pixels> Ready = new(StringComparer.OrdinalIgnoreCase);

    // Windows' icon handlers expect a single-threaded COM thread, which the thread pool's aren't. Newest first: what was
    // asked for last is what's on screen now.
    static readonly Lazy<BlockingCollection<Action>> Asking = new(() =>
    {
        var work = new BlockingCollection<Action>(new ConcurrentStack<Action>());
        var thread = new Thread(() =>
        {
            foreach (var ask in work.GetConsumingEnumerable()) { try { ask(); } catch { } }
        }) { IsBackground = true, Name = "Windows icons" };
        if (OperatingSystem.IsWindows()) thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return work;
    });

    static Task Ask(Action work)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Asking.Value.Add(() => { try { work(); } finally { done.SetResult(); } });
        return done.Task;
    }

    /// <summary>Reads the icons and type names a folder's list is about to show. Not for the UI thread, which would do it itself.</summary>
    public static async Task PrepareAsync(IReadOnlyList<Shellpane.Core.Sftp.FileEntry> entries)
    {
        if (!Available) return;
        var wanted = new Dictionary<string, (string Name, bool IsDirectory)>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entries)
        {
            var key = TypeKey(e.Name, e.IsDirectory);
            if (!TypeCache.ContainsKey(key)) wanted.TryAdd(key, (e.Name, e.IsDirectory));
        }
        if (wanted.Count == 0) return;
        var asked = Ask(() =>
        {
            foreach (var (key, (name, isDirectory)) in wanted)
            {
                Keep(key, () => LoadType(name, isDirectory));
                TypeName(name, isDirectory);
            }
        });
        // A handler that hangs mustn't hold up the list: it then shows without waiting for the icons.
        await Task.WhenAny(asked, Task.Delay(400)).ConfigureAwait(false);
    }

    /// <summary>Reads one place's own icon ahead of time (Desktop, a drive). Not for the UI thread.</summary>
    public static Task PrepareLocal(string path, bool isDirectory) =>
        !Available || IsNetwork(path) ? Task.CompletedTask :
        Ask(() => Keep(HasOwnIcon(path, isDirectory) ? "path:" + path : TypeKey(Path.GetFileName(path), isDirectory),
                       () => HasOwnIcon(path, isDirectory) ? Load(path, 0, false) : LoadType(Path.GetFileName(path), isDirectory)));

    public static Task PrepareStock(Stock id) => Available ? Ask(() => Keep("stock:" + id, () => LoadStock(id))) : Task.CompletedTask;

    static void Keep(string key, Func<Pixels?> load)
    {
        if (Ready.ContainsKey(key)) return;
        lock (IconCache) if (IconCache.ContainsKey(key)) return;
        // One that couldn't be read isn't remembered: the UI thread asks again when it's needed.
        if (load() is { } pixels) Ready[key] = pixels;
    }

    /// <summary>
    /// The icon to show for a file now, and, when the file has an icon of its own that hasn't been read yet (a program,
    /// a shortcut), a call to <paramref name="later"/> on the UI thread once it has.
    /// </summary>
    public static Bitmap? ForLocalNow(string path, bool isDirectory, Action<Bitmap> later)
    {
        if (!Available) return null;
        if (isDirectory || IsNetwork(path) || !HasOwnIcon(path, false)) return ForLocal(path, isDirectory);
        var key = "path:" + path;
        lock (IconCache) if (IconCache.TryGetValue(key, out var known)) return known ?? ForName(Path.GetFileName(path), false);
        if (Ready.ContainsKey(key)) return ForLocal(path, false);
        _ = Ask(() =>
        {
            Keep(key, () => Load(path, 0, false));
            if (Ready.ContainsKey(key))
                Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (ForLocal(path, false) is { } icon) later(icon); });
        });
        return ForName(Path.GetFileName(path), false);
    }

    /// <summary>Files whose icon is inside the file itself, so each one is looked up on its own.</summary>
    static readonly HashSet<string> OwnIcon = new(StringComparer.OrdinalIgnoreCase) { ".exe", ".lnk", ".ico", ".url", ".cpl", ".msc", ".scr", ".appref-ms" };

    static string Extension(string name)
    {
        var dot = name.LastIndexOf('.');
        return dot > 0 ? name[dot..] : "";
    }

    /// <summary>The icon of a file or folder on this PC, as Explorer draws it.</summary>
    public static Bitmap? ForLocal(string path, bool isDirectory)
    {
        if (!Available) return null;
        if (IsNetwork(path))
        {
            // Asking Windows for a network file's own icon reads it over the network (and waits if the server is away):
            // use the type's icon, and the network drive icon for a share's top.
            var trimmed = path.TrimEnd('\\');
            var isRoot = trimmed.Length <= 2 || (trimmed.StartsWith(@"\\") && trimmed.Count(c => c == '\\') <= 3);
            return isDirectory && isRoot ? ForStock(Stock.NetworkDrive) : ForName(Path.GetFileName(trimmed), isDirectory);
        }
        if (HasOwnIcon(path, isDirectory)) return Cached("path:" + path, () => Load(path, 0, false));
        return ForName(Path.GetFileName(path), isDirectory);
    }

    /// <summary>Folders with their own look (Desktop, Documents, Downloads, a drive's root) and self-iconed files: by path.</summary>
    static bool HasOwnIcon(string path, bool isDirectory) => isDirectory ? IsSpecialFolder(path) : OwnIcon.Contains(Extension(path));

    static string TypeKey(string name, bool isDirectory) => isDirectory ? "dir:" : "ext:" + Extension(name);

    /// <summary>The icon for a name by its type alone: server files, and ordinary local files.</summary>
    public static Bitmap? ForName(string name, bool isDirectory)
    {
        if (!Available) return null;
        return Cached(TypeKey(name, isDirectory), () => LoadType(name, isDirectory));
    }

    static Pixels? LoadType(string name, bool isDirectory) => isDirectory
        ? Load("folder", FILE_ATTRIBUTE_DIRECTORY, true)
        // A program on a server isn't this PC's program: show the generic program icon, not a lookup of a file that isn't here.
        : Load("file" + Extension(name), FILE_ATTRIBUTE_NORMAL, true);

    /// <summary>"Text Document", "JPEG image", "File folder"…, in the language Windows is set to.</summary>
    public static string? TypeName(string name, bool isDirectory)
    {
        if (!Available) return null;
        var key = TypeKey(name, isDirectory);
        if (TypeCache.TryGetValue(key, out var cached)) return cached;
        string? type = null;
        try
        {
            var info = new SHFILEINFO();
            var probe = isDirectory ? "folder" : "file" + Extension(name);
            var ok = SHGetFileInfo(probe, isDirectory ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_NORMAL, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(),
                                   SHGFI_TYPENAME | SHGFI_USEFILEATTRIBUTES) != IntPtr.Zero;
            type = ok && !string.IsNullOrEmpty(info.szTypeName) ? info.szTypeName : null;
        }
        catch { }
        TypeCache[key] = type;
        return type;
    }

    public enum Stock
    {
        ThisPC = 94, NetworkDrive = 9, NetworkDriveOffline = 10, Server = 15, ServerShare = 16, Network = 17, Folder = 3,
    }

    /// <summary>One of Windows' standard icons (This PC, network drive…).</summary>
    public static Bitmap? ForStock(Stock id)
    {
        if (!Available) return null;
        return Cached("stock:" + id, () => LoadStock(id));
    }

    /// <summary>
    /// One lookup, finished before any other starts: when two threads make a process's first lookup at the same time,
    /// Windows gives one of them no icon.
    /// </summary>
    static readonly Lazy<bool> ShellReady = new(() =>
    {
        var info = new SHFILEINFO();
        if (SHGetFileInfo("folder", FILE_ATTRIBUTE_DIRECTORY, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(), SHGFI_ICON | SHGFI_LARGEICON | SHGFI_USEFILEATTRIBUTES) == IntPtr.Zero)
            return false;
        if (info.hIcon != IntPtr.Zero) DestroyIcon(info.hIcon);
        return true;
    });

    static Pixels? LoadStock(Stock id)
    {
        _ = ShellReady.Value;
        var info = new SHSTOCKICONINFO { cbSize = (uint)Marshal.SizeOf<SHSTOCKICONINFO>() };
        if (SHGetStockIconInfo((uint)id, SHGSI_ICON | SHGSI_LARGEICON, ref info) != 0 || info.hIcon == IntPtr.Zero) return null;
        return ToPixels(info.hIcon);
    }

    static readonly Dictionary<char, (bool Network, DateTime At)> DriveKinds = new();

    /// <summary>A UNC path or a mapped network drive. GetDriveType doesn't touch the network; remembered for a few seconds.</summary>
    public static bool IsNetwork(string path)
    {
        if (path.StartsWith(@"\\")) return true;
        if (path.Length < 2 || path[1] != ':' || !char.IsLetter(path[0])) return false;
        var letter = char.ToUpperInvariant(path[0]);
        lock (DriveKinds)
        {
            if (DriveKinds.TryGetValue(letter, out var known) && (DateTime.UtcNow - known.At).TotalSeconds < 10) return known.Network;
        }
        bool network;
        try { network = new DriveInfo(letter + ":\\").DriveType == DriveType.Network; } catch { network = false; }
        lock (DriveKinds) DriveKinds[letter] = (network, DateTime.UtcNow);
        return network;
    }

    static bool IsSpecialFolder(string path)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(path);
        if (trimmed.Length <= 3) return true;  // a drive: C:\
        if (path.StartsWith(@"\\") && path.TrimEnd('\\').Count(c => c == '\\') <= 3) return true;  // \\server\share
        return SpecialFolders.Value.Contains(trimmed);
    }

    static readonly Lazy<HashSet<string>> SpecialFolders = new(() =>
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            home, Path.Combine(home, "Downloads"), Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
        };
    });

    /// <summary>On the UI thread: the bitmap made before, or one from pixels read in the background, or else read now.</summary>
    static Bitmap? Cached(string key, Func<Pixels?> load)
    {
        lock (IconCache)
        {
            if (IconCache.TryGetValue(key, out var b)) return b;
        }
        Bitmap? bitmap;
        try { bitmap = (Ready.TryRemove(key, out var pixels) ? pixels : load()) is { } p ? ToBitmap(p) : null; } catch { bitmap = null; }
        lock (IconCache) IconCache[key] = bitmap;
        return bitmap;
    }

    /// <summary>The 32-pixel icon: drawn at 16 it stays sharp on high-DPI screens.</summary>
    static Pixels? Load(string path, uint attributes, bool byAttributes)
    {
        _ = ShellReady.Value;
        var info = new SHFILEINFO();
        var flags = SHGFI_ICON | SHGFI_LARGEICON | (byAttributes ? SHGFI_USEFILEATTRIBUTES : 0);
        if (SHGetFileInfo(path, attributes, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(), flags) == IntPtr.Zero || info.hIcon == IntPtr.Zero)
            return null;
        return ToPixels(info.hIcon);
    }

    static Bitmap ToBitmap(Pixels p)
    {
        var handle = GCHandle.Alloc(p.Bgra, GCHandleType.Pinned);
        try
        {
            return new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Unpremul, handle.AddrOfPinnedObject(), new PixelSize(p.Width, p.Height), new Vector(96, 96), p.Width * 4);
        }
        finally { handle.Free(); }
    }

    /// <summary>Copies an HICON's pixels (with its alpha, or its mask for old icons), then frees it.</summary>
    static Pixels? ToPixels(IntPtr hIcon)
    {
        if (!GetIconInfo(hIcon, out var info)) { DestroyIcon(hIcon); return null; }
        var dc = CreateCompatibleDC(IntPtr.Zero);
        try
        {
            if (info.hbmColor == IntPtr.Zero || GetObject(info.hbmColor, Marshal.SizeOf<BITMAP>(), out var bm) == 0) return null;
            int w = bm.bmWidth, h = bm.bmHeight;
            var pixels = ReadBits(dc, info.hbmColor, w, h);
            if (pixels == null) return null;
            var hasAlpha = false;
            for (var i = 3; i < pixels.Length; i += 4) if (pixels[i] != 0) { hasAlpha = true; break; }
            if (!hasAlpha)
            {
                // An icon without alpha: opaque where the AND mask is black.
                var mask = info.hbmMask != IntPtr.Zero ? ReadBits(dc, info.hbmMask, w, h) : null;
                for (var i = 0; i < pixels.Length; i += 4) pixels[i + 3] = mask == null || mask[i] == 0 ? (byte)255 : (byte)0;
            }
            return new Pixels(pixels, w, h);
        }
        finally
        {
            DeleteDC(dc);
            if (info.hbmColor != IntPtr.Zero) DeleteObject(info.hbmColor);
            if (info.hbmMask != IntPtr.Zero) DeleteObject(info.hbmMask);
            DestroyIcon(hIcon);
        }
    }

    static byte[]? ReadBits(IntPtr dc, IntPtr bitmap, int w, int h)
    {
        var bmi = new BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32, biCompression = 0,
        };
        var pixels = new byte[w * h * 4];
        return GetDIBits(dc, bitmap, 0, (uint)h, pixels, ref bmi, 0) == 0 ? null : pixels;
    }

    // Windows shell (File Explorer's own lookups)

    const uint SHGFI_ICON = 0x100, SHGFI_LARGEICON = 0x0, SHGFI_TYPENAME = 0x400, SHGFI_USEFILEATTRIBUTES = 0x10;
    const uint SHGSI_ICON = 0x100, SHGSI_LARGEICON = 0x0;
    const uint FILE_ATTRIBUTE_DIRECTORY = 0x10, FILE_ATTRIBUTE_NORMAL = 0x80;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SHSTOCKICONINFO
    {
        public uint cbSize;
        public IntPtr hIcon;
        public int iSysImageIndex;
        public int iIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szPath;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ICONINFO
    {
        [MarshalAs(UnmanagedType.Bool)] public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BITMAP
    {
        public int bmType;
        public int bmWidth;
        public int bmHeight;
        public int bmWidthBytes;
        public ushort bmPlanes;
        public ushort bmBitsPixel;
        public IntPtr bmBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
        // Room for the colour table GetDIBits may write for a 1-bit mask.
        public uint c0, c1, c2, c3;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr SHGetFileInfo(string path, uint attributes, ref SHFILEINFO info, uint size, uint flags);

    [DllImport("shell32.dll")]
    static extern int SHGetStockIconInfo(uint id, uint flags, ref SHSTOCKICONINFO info);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool GetIconInfo(IntPtr icon, out ICONINFO info);

    [DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr icon);

    [DllImport("gdi32.dll")]
    static extern int GetObject(IntPtr handle, int size, out BITMAP bitmap);

    [DllImport("gdi32.dll")]
    static extern int GetDIBits(IntPtr dc, IntPtr bitmap, uint start, uint lines, byte[] bits, ref BITMAPINFOHEADER info, uint usage);

    [DllImport("gdi32.dll")]
    static extern IntPtr CreateCompatibleDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    static extern bool DeleteDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    static extern bool DeleteObject(IntPtr handle);
}

/// <summary>Explorer's own verbs on a local file: Properties, Open with.</summary>
public static class ShellVerbs
{
    /// <summary>Windows' Properties window for a file or folder on this PC (Alt+Enter in Explorer).</summary>
    public static bool ShowProperties(string path)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var info = new SHELLEXECUTEINFO
        {
            cbSize = Marshal.SizeOf<SHELLEXECUTEINFO>(),
            lpVerb = "properties",
            lpFile = path,
            nShow = 5,
            fMask = SEE_MASK_INVOKEIDLIST,
        };
        return ShellExecuteEx(ref info);
    }

    /// <summary>"Open with…": Windows' app chooser for a file on this PC.</summary>
    public static void OpenWith(string path)
    {
        if (!OperatingSystem.IsWindows()) return;
        var p = new System.Diagnostics.ProcessStartInfo("rundll32.exe") { UseShellExecute = false };
        p.ArgumentList.Add("shell32.dll,OpenAs_RunDLL");
        p.ArgumentList.Add(path);
        System.Diagnostics.Process.Start(p);
    }

    const uint SEE_MASK_INVOKEIDLIST = 0x0000000C;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SHELLEXECUTEINFO
    {
        public int cbSize;
        public uint fMask;
        public IntPtr hwnd;
        public string? lpVerb;
        public string? lpFile;
        public string? lpParameters;
        public string? lpDirectory;
        public int nShow;
        public IntPtr hInstApp;
        public IntPtr lpIDList;
        public string? lpClass;
        public IntPtr hkeyClass;
        public uint dwHotKey;
        public IntPtr hIcon;
        public IntPtr hProcess;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool ShellExecuteEx(ref SHELLEXECUTEINFO info);
}
