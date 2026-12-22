using Shellpane.App.Theme;
using Shellpane.Core.Shares;

namespace Shellpane.App.Views;

/// <summary>What the sidebar shows that Windows has to be asked for, which can wait on a server or a slow drive.</summary>
sealed record SidebarFacts(IReadOnlyList<NetworkShare> Shares, IReadOnlyDictionary<string, string> DriveLabels, IReadOnlySet<string> MissingFolders)
{
    /// <summary>Until Windows has answered: no shares, plain drive names, and every usual folder there.</summary>
    public static readonly SidebarFacts Unknown = new([], new Dictionary<string, string>(), new HashSet<string>());

    public bool SameAs(SidebarFacts other) =>
        Shares.SequenceEqual(other.Shares) && MissingFolders.SetEquals(other.MissingFolders) && DriveLabels.Count == other.DriveLabels.Count &&
        DriveLabels.All(kv => other.DriveLabels.TryGetValue(kv.Key, out var v) && v == kv.Value);

    /// <summary>Not for the UI thread.</summary>
    public static SidebarFacts Ask(INetworkShares shares)
    {
        IReadOnlyList<NetworkShare> found;
        try { found = shares.List(); } catch { found = []; }
        var labels = new Dictionary<string, string>();
        if (OperatingSystem.IsWindows())
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if (d.DriveType != DriveType.Network && d.IsReady && !string.IsNullOrEmpty(d.VolumeLabel))
                        labels[d.Name] = $"{d.VolumeLabel} ({d.Name.TrimEnd('\\')})";
                }
                catch { }
            }
        }
        // A usual folder can be on a server too (moved there by an organisation), so whether it's there is asked here.
        var missing = QuickAccess().Select(q => q.Path).Where(p => !Directory.Exists(p)).ToHashSet();
        return new SidebarFacts(found, labels, missing);
    }

    /// <summary>The folders under Quick access, as Windows names them on this PC.</summary>
    public static List<(string Name, string Path, string Icon)> QuickAccess()
    {
        static string Of(Environment.SpecialFolder f) => Environment.GetFolderPath(f);
        var all = new List<(string Name, string Path, string Icon)>
        {
            ("Desktop", Of(Environment.SpecialFolder.DesktopDirectory), Icons.Desktop),
            ("Downloads", Path.Combine(Of(Environment.SpecialFolder.UserProfile), "Downloads"), Icons.Download),
            ("Documents", Of(Environment.SpecialFolder.MyDocuments), Icons.Document),
            ("Pictures", Of(Environment.SpecialFolder.MyPictures), Icons.Pictures),
            ("Music", Of(Environment.SpecialFolder.MyMusic), Icons.Music),
            ("Videos", Of(Environment.SpecialFolder.MyVideos), Icons.Videos),
        };
        all.RemoveAll(q => string.IsNullOrEmpty(q.Path));
        return all;
    }
}
