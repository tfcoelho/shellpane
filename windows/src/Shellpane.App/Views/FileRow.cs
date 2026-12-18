using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Media;
using Shellpane.App.Services;
using Shellpane.App.Theme;
using Shellpane.Core.Sftp;

namespace Shellpane.App.Views;

/// <summary>One line in a pane's list.</summary>
public sealed class FileRow : INotifyPropertyChanged
{
    static readonly Geometry FolderGeometry = StreamGeometry.Parse(Icons.Folder);
    static readonly Geometry FileGeometry = StreamGeometry.Parse(Icons.File);
    static readonly Geometry LinkGeometry = StreamGeometry.Parse(Icons.Link);
    static readonly Geometry DriveGeometry = StreamGeometry.Parse(Icons.Drive);
    bool _marked;

    public FileRow(FileEntry entry, bool isDrive = false, bool isRemote = false)
    {
        Entry = entry;
        IsDrive = isDrive;
        IsRemote = isRemote;
    }

    public bool IsRemote { get; }
    Avalonia.Media.Imaging.Bitmap? _shellIcon;
    bool _shellIconLoaded;

    /// <summary>Windows' own icon for it, as File Explorer shows it (null where there is none: then the vector icon).</summary>
    public Avalonia.Media.Imaging.Bitmap? ShellIcon
    {
        get
        {
            if (_shellIconLoaded) return _shellIcon;
            _shellIconLoaded = true;
            _shellIcon = IsRemote ? ShellIcons.ForName(Name, IsDirectory) : ShellIcons.ForLocal(Entry.Path, IsDirectory || IsDrive);
            return _shellIcon;
        }
    }

    /// <summary>File Explorer's Type column: Windows' name for the file type ("Text Document"), else ours.</summary>
    public string TypeText => IsDrive ? Kind : (ShellIcons.TypeName(Name, IsDirectory) ?? Kind);

    public FileEntry Entry { get; }
    public bool IsDrive { get; }
    /// <summary>In search results: the folder it was found in, relative to where the search started.</summary>
    public string Folder { get; init; } = "";
    public string Name => Entry.Name;
    public bool IsDirectory => Entry.IsDirectory;
    public bool IsLink => Entry.Attributes.FileType == FileType.Symlink;

    public Geometry IconGeometry => IsDrive ? DriveGeometry : IsDirectory ? FolderGeometry : IsLink ? LinkGeometry : FileGeometry;
    public string IconBrushKey => IsDirectory || IsDrive ? "SpAccentText" : "SpTextMuted";
    public double RowOpacity => Entry.IsHidden ? 0.55 : 1.0;

    public string SizeText => IsDrive ? (Entry.Attributes.Size is ulong s ? Format.Size(s) : "") :
        IsDirectory ? "" : Format.ExplorerSize(Entry.Attributes.Size ?? 0);
    public long SizeSort => IsDirectory ? -1 : (long)(Entry.Attributes.Size ?? 0);
    public string ModifiedText => IsDrive ? "" : Format.ExplorerDate(Entry.Attributes.ModificationDate);
    public long ModifiedSort => Entry.Attributes.ModificationTime ?? 0;
    public string Permissions => IsDrive ? "" : Entry.Attributes.PermissionString;

    public string Kind
    {
        get
        {
            if (IsDrive) return DriveKind(Entry.Path);
            if (IsDirectory) return IsLink ? "Folder link" : "File folder";
            if (IsLink) return "Link";
            var dot = Name.LastIndexOf('.');
            return dot > 0 && dot < Name.Length - 1 ? Name[(dot + 1)..].ToUpperInvariant() + " file" : "File";
        }
    }

    static string DriveKind(string root)
    {
        try
        {
            return new DriveInfo(root).DriveType switch
            {
                DriveType.Network => "Network Drive",
                DriveType.Removable => "Removable Disk",
                DriveType.CDRom => "CD Drive",
                _ => "Local Disk",
            };
        }
        catch { return "Drive"; }
    }

    /// <summary>Marked with Space or Insert, commander style. Commands act on marked items when there are any.</summary>
    public bool IsMarked
    {
        get => _marked;
        set
        {
            if (_marked == value) return;
            _marked = value;
            Changed();
            Changed(nameof(NameWeight));
            Changed(nameof(NameBrush));
        }
    }

    public FontWeight NameWeight => _marked ? FontWeight.Bold : FontWeight.Normal;
    public object NameBrush => _marked ? Palette.Brush("SpMarked") : AvaloniaProperty.UnsetValue;

    public event PropertyChangedEventHandler? PropertyChanged;
    void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>Folders first, then names as people read them: "file 2" before "file 10".</summary>
public sealed class NaturalComparer : IComparer<string>
{
    public static readonly NaturalComparer Instance = new();

    public int Compare(string? a, string? b)
    {
        if (a == null || b == null) return string.Compare(a, b, StringComparison.Ordinal);
        int i = 0, j = 0;
        while (i < a.Length && j < b.Length)
        {
            if (char.IsDigit(a[i]) && char.IsDigit(b[j]))
            {
                var si = i; while (i < a.Length && char.IsDigit(a[i])) i++;
                var sj = j; while (j < b.Length && char.IsDigit(b[j])) j++;
                var na = a[si..i].TrimStart('0');
                var nb = b[sj..j].TrimStart('0');
                if (na.Length != nb.Length) return na.Length.CompareTo(nb.Length);
                var c = string.CompareOrdinal(na, nb);
                if (c != 0) return c;
                continue;
            }
            var x = string.Compare(a[i].ToString(), b[j].ToString(), StringComparison.CurrentCultureIgnoreCase);
            if (x != 0) return x;
            i++; j++;
        }
        var rest = (a.Length - i).CompareTo(b.Length - j);
        return rest != 0 ? rest : string.CompareOrdinal(a, b);
    }
}

sealed class RowComparer(Func<FileRow, FileRow, int> compare) : System.Collections.IComparer
{
    public int Compare(object? x, object? y) => x is FileRow a && y is FileRow b ? compare(a, b) : 0;

    public static int FoldersFirst(FileRow a, FileRow b) => a.IsDirectory == b.IsDirectory ? 0 : a.IsDirectory ? -1 : 1;

    public static readonly RowComparer ByName = new((a, b) => FoldersFirst(a, b) is var f and not 0 ? f : NaturalComparer.Instance.Compare(a.Name, b.Name));
    public static readonly RowComparer BySize = new((a, b) => a.SizeSort.CompareTo(b.SizeSort) is var s and not 0 ? s : NaturalComparer.Instance.Compare(a.Name, b.Name));
    public static readonly RowComparer ByDate = new((a, b) => a.ModifiedSort.CompareTo(b.ModifiedSort) is var s and not 0 ? s : NaturalComparer.Instance.Compare(a.Name, b.Name));
    public static readonly RowComparer ByFolder = new((a, b) => NaturalComparer.Instance.Compare(a.Folder, b.Folder) is var f and not 0 ? f : ByName.Compare(a, b));
    public static readonly RowComparer ByKind = new((a, b) => FoldersFirst(a, b) is var f and not 0 ? f : string.Compare(a.TypeText, b.TypeText, StringComparison.CurrentCultureIgnoreCase) is var k and not 0 ? k : NaturalComparer.Instance.Compare(a.Name, b.Name));
}
