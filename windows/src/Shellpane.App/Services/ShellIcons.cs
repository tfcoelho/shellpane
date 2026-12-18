using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Shellpane.App.Services;

/// <summary>
/// Windows' own icons and type names, the ones File Explorer shows: per file type ("Text Document"), per file where the file
/// carries its own (programs, shortcuts), and for special folders, drives and network drives. Elsewhere (tests on Linux)
/// everything is null and the app falls back to its vector icons.
/// </summary>
public static class ShellIcons
{
    public static bool Available { get; } = OperatingSystem.IsWindows();

    static readonly Dictionary<string, Bitmap?> IconCache = new(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<string, string?> TypeCache = new(StringComparer.OrdinalIgnoreCase);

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
        // Folders with their own look (Desktop, Documents, Downloads, a drive's root) and self-iconed files: by path.
        var byPath = isDirectory ? IsSpecialFolder(path) : OwnIcon.Contains(Extension(path));
        if (byPath) return Cached("path:" + path, () => Load(path, 0, false));
        return ForName(Path.GetFileName(path), isDirectory);
    }

    /// <summary>The icon for a name by its type alone: server files, and ordinary local files.</summary>
    public static Bitmap? ForName(string name, bool isDirectory)
    {
        if (!Available) return null;
        if (isDirectory) return Cached("dir:", () => Load("folder", FILE_ATTRIBUTE_DIRECTORY, true));
        var ext = Extension(name);
        // A program on a server isn't this PC's program: show the generic program icon, not a lookup of a file that isn't here.
        return Cached("ext:" + ext, () => Load(ext.Length == 0 ? "file" : "file" + ext, FILE_ATTRIBUTE_NORMAL, true));
    }

    /// <summary>"Text Document", "JPEG image", "File folder"…, in the language Windows is set to.</summary>
    public static string? TypeName(string name, bool isDirectory)
    {
        if (!Available) return null;
        var key = isDirectory ? "dir:" : "ext:" + Extension(name);
        lock (TypeCache)
        {
            if (TypeCache.TryGetValue(key, out var cached)) return cached;
        }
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
        lock (TypeCache) TypeCache[key] = type;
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
        return Cached("stock:" + id, () =>
        {
            var info = new SHSTOCKICONINFO { cbSize = (uint)Marshal.SizeOf<SHSTOCKICONINFO>() };
            if (SHGetStockIconInfo((uint)id, SHGSI_ICON | SHGSI_LARGEICON, ref info) != 0 || info.hIcon == IntPtr.Zero) return null;
            return ToBitmap(info.hIcon);
        });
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
        foreach (var f in new[]
                 {
                     Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.MyDocuments,
                     Environment.SpecialFolder.MyPictures, Environment.SpecialFolder.MyMusic, Environment.SpecialFolder.MyVideos,
                 })
        {
            if (string.Equals(Environment.GetFolderPath(f), trimmed, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return string.Equals(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"), trimmed,
                             StringComparison.OrdinalIgnoreCase);
    }

    static Bitmap? Cached(string key, Func<Bitmap?> load)
    {
        lock (IconCache)
        {
            if (IconCache.TryGetValue(key, out var b)) return b;
        }
        Bitmap? bitmap;
        try { bitmap = load(); } catch { bitmap = null; }
        lock (IconCache) IconCache[key] = bitmap;
        return bitmap;
    }

    /// <summary>The 32-pixel icon: drawn at 16 it stays sharp on high-DPI screens.</summary>
    static Bitmap? Load(string path, uint attributes, bool byAttributes)
    {
        var info = new SHFILEINFO();
        var flags = SHGFI_ICON | SHGFI_LARGEICON | (byAttributes ? SHGFI_USEFILEATTRIBUTES : 0);
        if (SHGetFileInfo(path, attributes, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(), flags) == IntPtr.Zero || info.hIcon == IntPtr.Zero)
            return null;
        return ToBitmap(info.hIcon);
    }

    /// <summary>Copies an HICON's pixels (with its alpha, or its mask for old icons) into an Avalonia bitmap, then frees it.</summary>
    static Bitmap? ToBitmap(IntPtr hIcon)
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
            var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            try
            {
                return new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Unpremul, handle.AddrOfPinnedObject(), new PixelSize(w, h), new Vector(96, 96), w * 4);
            }
            finally { handle.Free(); }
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
