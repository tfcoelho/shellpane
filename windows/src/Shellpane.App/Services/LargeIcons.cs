using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Shellpane.App.Services;

/// <summary>Icon view's big pictures: a file's thumbnail or full-size icon on this PC, and the type's big icon for a server's files.</summary>
public static partial class ShellIcons
{
    static readonly Dictionary<string, Bitmap?> Large = new(StringComparer.OrdinalIgnoreCase);
    static readonly HashSet<string> LargeAsked = new(StringComparer.OrdinalIgnoreCase);
    const int LargeKept = 1500;

    /// <summary>
    /// The big icon if it has been read, else null and a call to <paramref name="later"/> on the UI thread once it has.
    /// <paramref name="stamp"/> (the file's date) makes a changed picture's thumbnail read again.
    /// </summary>
    public static Bitmap? LargeFor(string path, string name, bool isDirectory, bool isRemote, long stamp, Action later)
    {
        if (!Available) return null;
        var byType = isRemote || IsNetwork(path);
        var key = byType ? TypeKey(name, isDirectory) : $"{path}|{stamp}";
        if (Large.TryGetValue(key, out var known)) return known;
        if (!LargeAsked.Add(key)) return null;
        _ = Ask(() =>
        {
            var pixels = byType ? LoadLargeType(name, isDirectory) : LoadPicture(path, 128) ?? LoadLargeType(name, isDirectory);
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                LargeAsked.Remove(key);
                if (Large.Count >= LargeKept) Large.Clear();  // what's on screen is read again
                Large[key] = pixels is { } p ? ToLargeBitmap(p) : null;
                later();
            }, Avalonia.Threading.DispatcherPriority.Background);
        });
        return null;
    }

    /// <summary>Windows' own preview picture of a document or video (or the file's icon), for a closer look at it.</summary>
    public static async Task<Bitmap?> PreviewAsync(string path, int size)
    {
        if (!Available) return null;
        (byte[], int, int, bool)? pixels = null;
        await Ask(() => pixels = LoadPicture(path, size));
        return pixels is { } p ? ToLargeBitmap(p) : null;
    }

    static Bitmap ToLargeBitmap((byte[] Bits, int Width, int Height, bool Premultiplied) p)
    {
        var handle = GCHandle.Alloc(p.Bits, GCHandleType.Pinned);
        try
        {
            return new Bitmap(PixelFormat.Bgra8888, p.Premultiplied ? AlphaFormat.Premul : AlphaFormat.Unpremul, handle.AddrOfPinnedObject(),
                              new PixelSize(p.Width, p.Height), new Vector(96, 96), p.Width * 4);
        }
        finally { handle.Free(); }
    }

    /// <summary>The type's 48-pixel icon from Windows' own list.</summary>
    static (byte[], int, int, bool)? LoadLargeType(string name, bool isDirectory)
    {
        try
        {
            _ = ShellReady.Value;
            var info = new SHFILEINFO();
            var probe = isDirectory ? "folder" : "file" + Extension(name);
            if (SHGetFileInfo(probe, isDirectory ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_NORMAL, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(),
                              SHGFI_SYSICONINDEX | SHGFI_USEFILEATTRIBUTES) == IntPtr.Zero) return null;
            var id = typeof(IImageList).GUID;
            if (SHGetImageList(SHIL_EXTRALARGE, ref id, out var list) != 0 || list == null) return null;
            if (list.GetIcon(info.iIcon, 1 /* transparent */, out var icon) != 0 || icon == IntPtr.Zero) return null;
            return ToPixels(icon) is { } p ? (p.Bgra, p.Width, p.Height, false) : null;
        }
        catch { return null; }
    }

    /// <summary>What Explorer shows for a file on this PC: a picture's thumbnail, or its icon at full size.</summary>
    static (byte[], int, int, bool)? LoadPicture(string path, int size)
    {
        IntPtr bitmap = IntPtr.Zero;
        try
        {
            _ = ShellReady.Value;
            var id = typeof(IShellItemImageFactory).GUID;
            if (SHCreateItemFromParsingName(path, IntPtr.Zero, ref id, out var item) != 0 || item == null) return null;
            if (item.GetImage(new SIZE { cx = size, cy = size }, 0, out bitmap) != 0 || bitmap == IntPtr.Zero) return null;
            if (GetObject(bitmap, Marshal.SizeOf<BITMAP>(), out var bm) == 0) return null;
            var dc = CreateCompatibleDC(IntPtr.Zero);
            try
            {
                if (ReadBits(dc, bitmap, bm.bmWidth, bm.bmHeight) is not { } bits) return null;
                var alpha = false;
                for (var i = 3; i < bits.Length && !alpha; i += 4) alpha = bits[i] != 0;
                if (!alpha) for (var i = 3; i < bits.Length; i += 4) bits[i] = 255;  // a photo's thumbnail has no transparency
                return (bits, bm.bmWidth, bm.bmHeight, true);
            }
            finally { DeleteDC(dc); }
        }
        catch { return null; }
        finally { if (bitmap != IntPtr.Zero) DeleteObject(bitmap); }
    }

    const uint SHGFI_SYSICONINDEX = 0x4000;
    const int SHIL_EXTRALARGE = 2;

    [StructLayout(LayoutKind.Sequential)]
    struct SIZE { public int cx, cy; }

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(SIZE size, int flags, out IntPtr bitmap);
    }

    [ComImport, Guid("46EB5926-582E-4017-9FDF-E8998DAA0950"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IImageList
    {
        [PreserveSig] int Add(IntPtr image, IntPtr mask, out int index);
        [PreserveSig] int ReplaceIcon(int i, IntPtr icon, out int index);
        [PreserveSig] int SetOverlayImage(int image, int overlay);
        [PreserveSig] int Replace(int i, IntPtr image, IntPtr mask);
        [PreserveSig] int AddMasked(IntPtr image, int mask, out int index);
        [PreserveSig] int Draw(IntPtr parameters);
        [PreserveSig] int Remove(int i);
        [PreserveSig] int GetIcon(int i, int flags, out IntPtr icon);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHCreateItemFromParsingName(string path, IntPtr context, ref Guid id, [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory? item);

    [DllImport("shell32.dll", EntryPoint = "#727")]
    static extern int SHGetImageList(int which, ref Guid id, [MarshalAs(UnmanagedType.Interface)] out IImageList? list);
}
