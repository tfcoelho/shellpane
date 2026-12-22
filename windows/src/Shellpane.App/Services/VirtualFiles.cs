using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;
using System.Text;
using Avalonia.Threading;
using Shellpane.Core.Sftp;
using Shellpane.Core.Transfer;

namespace Shellpane.App.Services;

/// <summary>
/// Files on a server, offered to Explorer (and any other app) in a drag: their names and sizes straight away, their contents
/// when they're dropped and asked for. Each file is then downloaded to a private temp file, which goes once it's been read.
/// </summary>
[SupportedOSPlatform("windows")]
[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class VirtualFiles : IDataObject, VirtualFiles.IDataObjectAsyncCapability
{
    readonly IFileSystemOps _ops;
    readonly IReadOnlyList<FileEntry> _entries;
    readonly string _format;
    readonly string _key;
    readonly short _descriptor, _contents, _ours, _preferred;
    Task<List<(string Name, FileEntry Entry)>>? _files;
    bool _async = true, _running;

    /// <param name="format">Shellpane's own clipboard format, so a drop inside the window is recognised by <paramref name="key"/>.</param>
    public VirtualFiles(IFileSystemOps ops, IReadOnlyList<FileEntry> entries, string format, string key)
    {
        _ops = ops;
        _entries = entries;
        _format = format;
        _key = key;
        _descriptor = Format("FileGroupDescriptorW");
        _contents = Format("FileContents");
        _preferred = Format("Preferred DropEffect");
        _ours = Format(format);
    }

    static short Format(string name) => unchecked((short)RegisterClipboardFormat(name));

    /// <summary>Drags until the mouse button is let go. On the UI thread, which stays responsive meanwhile.</summary>
    public void Drag()
    {
        // Copying is offered first: a file on a server is never removed because it was dropped somewhere else.
        DoDragDrop(this, new Source(), 1 | 2, out _);
    }

    /// <summary>Everything in the drag: folders first, then what's in them, by path below the drop.</summary>
    Task<List<(string Name, FileEntry Entry)>> Files() => _files ??= Task.Run(async () =>
    {
        var all = new List<(string, FileEntry)>();
        async Task Add(FileEntry e, string name)
        {
            // Explorer takes names up to 259 characters. A link to a folder could lead round in circles.
            if (name.Length > 259 || (e.Attributes.FileType == FileType.Symlink && e.TargetType == FileType.Directory)) return;
            all.Add((name, e));
            if (e.Attributes.FileType != FileType.Directory) return;
            foreach (var child in await _ops.ListAsync(e.Path).ConfigureAwait(false)) await Add(child, name + "\\" + FileNames.LocalSafe(child.Name)).ConfigureAwait(false);
        }
        foreach (var e in _entries) await Add(e, FileNames.LocalSafe(e.Name)).ConfigureAwait(false);
        return all;
    });

    /// <summary>
    /// Explorer waits for the answer. Its question arrives on the UI thread, which keeps drawing and answering while the server is
    /// being read; on any other thread, waiting is all there is to do.
    /// </summary>
    static T Wait<T>(Task<T> task)
    {
        if (!task.IsCompleted && Dispatcher.UIThread.CheckAccess())
        {
            var frame = new DispatcherFrame();
            _ = task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
            Dispatcher.UIThread.PushFrame(frame);
        }
        return task.GetAwaiter().GetResult();
    }

    byte[] Descriptors()
    {
        var files = Wait(Files());
        var bytes = new byte[4 + files.Count * DescriptorSize];
        BitConverter.TryWriteBytes(bytes, files.Count);
        for (var i = 0; i < files.Count; i++)
        {
            var (name, entry) = files[i];
            var at = bytes.AsSpan(4 + i * DescriptorSize, DescriptorSize);
            var folder = entry.Attributes.FileType == FileType.Directory;
            uint flags = FD_ATTRIBUTES | FD_PROGRESSUI | FD_UNICODE;
            BitConverter.TryWriteBytes(at[36..], folder ? 0x10u : 0x80u);
            if (entry.Attributes.ModificationDate is { } when)
            {
                flags |= FD_WRITESTIME;
                BitConverter.TryWriteBytes(at[56..], when.ToFileTime());
            }
            // A link's own size isn't its file's.
            if (!folder && entry.Attributes.FileType != FileType.Symlink && entry.Attributes.Size is ulong size)
            {
                flags |= FD_FILESIZE;
                BitConverter.TryWriteBytes(at[64..], (uint)(size >> 32));
                BitConverter.TryWriteBytes(at[68..], (uint)size);
            }
            BitConverter.TryWriteBytes(at, flags);
            Encoding.Unicode.GetBytes(name, at[72..]);
        }
        return bytes;
    }

    IntPtr Contents(int index)
    {
        var files = Wait(Files());
        if (index < 0 || index >= files.Count) throw new COMException("No such file", DV_E_LINDEX);
        var entry = files[index].Entry;
        var temp = Path.Combine(Path.GetTempPath(), "shellpane-" + Guid.NewGuid().ToString("N"));
        Wait(Task.Run(async () =>
        {
            await TransferFile.CopyAsync(entry, _ops, LocalOps.Shared, temp).ConfigureAwait(false);
            return true;
        }));
        // The stream deletes the file when its reader lets go of it.
        Marshal.ThrowExceptionForHR(SHCreateStreamOnFileEx(temp, STGM_DELETEONRELEASE | STGM_SHARE_DENY_WRITE, 0, false, IntPtr.Zero, out var stream));
        return stream;
    }

    // IDataObject

    public void GetData(ref FORMATETC format, out STGMEDIUM medium)
    {
        medium = default;
        try
        {
            var f = format.cfFormat;
            if (f == _contents && format.tymed.HasFlag(TYMED.TYMED_ISTREAM))
            {
                medium.unionmember = Contents(format.lindex);
                medium.tymed = TYMED.TYMED_ISTREAM;
                return;
            }
            if (!format.tymed.HasFlag(TYMED.TYMED_HGLOBAL)) throw new COMException("Not offered that way", DV_E_TYMED);
            var bytes = f == _descriptor ? Descriptors() : f == _ours ? Encoding.UTF8.GetBytes(_key) : f == _preferred ? BitConverter.GetBytes(1)
                : throw new COMException("Not offered", DV_E_FORMATETC);
            var memory = GlobalAlloc(0x42, (nuint)bytes.Length);  // movable, zeroed
            if (memory == IntPtr.Zero) throw new OutOfMemoryException();
            var to = GlobalLock(memory);
            Marshal.Copy(bytes, 0, to, bytes.Length);
            GlobalUnlock(memory);
            medium.unionmember = memory;
            medium.tymed = TYMED.TYMED_HGLOBAL;
        }
        catch (Exception e) when (e is not COMException)
        {
            CrashGuard.Log("dragging a server's files out", e);
            throw new COMException(e.Message, E_FAIL);  // Explorer says the copy failed
        }
    }

    public int QueryGetData(ref FORMATETC format)
    {
        var f = format.cfFormat;
        if (f == _contents) return format.tymed.HasFlag(TYMED.TYMED_ISTREAM) ? 0 : DV_E_TYMED;
        if (f == _descriptor || f == _ours || f == _preferred) return format.tymed.HasFlag(TYMED.TYMED_HGLOBAL) ? 0 : DV_E_TYMED;
        return DV_E_FORMATETC;
    }

    public IEnumFORMATETC EnumFormatEtc(DATADIR direction)
    {
        if (direction != DATADIR.DATADIR_GET) throw new NotImplementedException();
        FORMATETC One(short f, TYMED how) => new() { cfFormat = f, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = -1, tymed = how };
        FORMATETC[] all = [One(_ours, TYMED.TYMED_HGLOBAL), One(_descriptor, TYMED.TYMED_HGLOBAL), One(_contents, TYMED.TYMED_ISTREAM), One(_preferred, TYMED.TYMED_HGLOBAL)];
        Marshal.ThrowExceptionForHR(SHCreateStdEnumFmtEtc((uint)all.Length, all, out var list));
        return list;
    }

    public void GetDataHere(ref FORMATETC format, ref STGMEDIUM medium) => throw new COMException("Not offered that way", DV_E_TYMED);

    public int GetCanonicalFormatEtc(ref FORMATETC formatIn, out FORMATETC formatOut)
    {
        formatOut = formatIn;
        formatOut.ptd = IntPtr.Zero;
        return 0x00040130;  // DATA_S_SAMEFORMATETC
    }

    // Explorer tells how the drop went, and hangs its picture on the drag; neither is needed here.
    public void SetData(ref FORMATETC formatIn, ref STGMEDIUM medium, bool release) { if (release) ReleaseStgMedium(ref medium); }
    public int DAdvise(ref FORMATETC format, ADVF advf, IAdviseSink sink, out int connection) { connection = 0; return OLE_E_ADVISENOTSUPPORTED; }
    public void DUnadvise(int connection) => throw new COMException("", OLE_E_ADVISENOTSUPPORTED);
    public int EnumDAdvise(out IEnumSTATDATA? list) { list = null; return OLE_E_ADVISENOTSUPPORTED; }

    // Explorer copies in the background: the drag ends when the button is let go, not when the last file has arrived.

    public void SetAsyncMode(bool on) => _async = on;
    public void GetAsyncMode(out bool on) => on = _async;
    public void StartOperation(IntPtr reserved) => _running = true;
    public void InOperation(out bool running) => running = _running;
    public void EndOperation(int result, IntPtr reserved, uint effects) => _running = false;

    [ComImport, Guid("3D8B0590-F691-11d2-8EA9-006097DF5BD4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IDataObjectAsyncCapability
    {
        void SetAsyncMode([MarshalAs(UnmanagedType.Bool)] bool on);
        void GetAsyncMode([MarshalAs(UnmanagedType.Bool)] out bool on);
        void StartOperation(IntPtr reserved);
        void InOperation([MarshalAs(UnmanagedType.Bool)] out bool running);
        void EndOperation(int result, IntPtr reserved, uint effects);
    }

    [ComImport, Guid("00000121-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDropSource
    {
        [PreserveSig] int QueryContinueDrag([MarshalAs(UnmanagedType.Bool)] bool escape, uint keys);
        [PreserveSig] int GiveFeedback(uint effect);
    }

    sealed class Source : IDropSource
    {
        public int QueryContinueDrag(bool escape, uint keys) => escape ? 0x00040101 : (keys & 1) == 0 ? 0x00040100 : 0;  // cancel, drop, go on
        public int GiveFeedback(uint effect) => 0x00040102;  // Windows' own pointers
    }

    const int DescriptorSize = 592;
    const uint FD_ATTRIBUTES = 0x4, FD_WRITESTIME = 0x20, FD_FILESIZE = 0x40, FD_PROGRESSUI = 0x4000, FD_UNICODE = 0x80000000;
    const uint STGM_DELETEONRELEASE = 0x04000000, STGM_SHARE_DENY_WRITE = 0x20;
    const int DV_E_FORMATETC = unchecked((int)0x80040064), DV_E_LINDEX = unchecked((int)0x80040068), DV_E_TYMED = unchecked((int)0x80040069),
        OLE_E_ADVISENOTSUPPORTED = unchecked((int)0x80040003), E_FAIL = unchecked((int)0x80004005);

    [DllImport("ole32.dll")]
    static extern int DoDragDrop(IDataObject data, IDropSource source, uint allowed, out uint effect);

    [DllImport("ole32.dll")]
    static extern void ReleaseStgMedium(ref STGMEDIUM medium);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint RegisterClipboardFormat(string name);

    [DllImport("shell32.dll")]
    static extern int SHCreateStdEnumFmtEtc(uint count, [MarshalAs(UnmanagedType.LPArray)] FORMATETC[] formats, out IEnumFORMATETC list);

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    static extern int SHCreateStreamOnFileEx(string path, uint mode, uint attributes, [MarshalAs(UnmanagedType.Bool)] bool create, IntPtr template, out IntPtr stream);

    [DllImport("kernel32.dll")]
    static extern IntPtr GlobalAlloc(uint flags, nuint size);
    [DllImport("kernel32.dll")]
    static extern IntPtr GlobalLock(IntPtr memory);
    [DllImport("kernel32.dll")]
    static extern bool GlobalUnlock(IntPtr memory);
}
