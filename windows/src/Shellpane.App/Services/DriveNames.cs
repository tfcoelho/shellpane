using System.Collections.Concurrent;

namespace Shellpane.App.Services;

/// <summary>
/// What drives are called ("Windows (C:)"), as far as is known. Asking a drive can wait for it to spin up or for a card
/// reader to answer, so it's asked in the background, where its folder is being read anyway; the UI uses what's here.
/// </summary>
static class DriveNames
{
    static readonly ConcurrentDictionary<string, string> Known = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>"Windows (C:)" or "Local Disk (C:)", as Explorer names a drive; "\\nas\media" for a share.</summary>
    public static string Title(string root)
    {
        var letter = root.TrimEnd('\\', '/');
        if (!OperatingSystem.IsWindows() || letter.Length != 2) return letter.Length > 0 ? letter : root;
        if (ShellIcons.IsNetwork(root)) return $"Network Drive ({letter})";
        return Known.TryGetValue(letter, out var name) ? name : $"Local Disk ({letter})";
    }

    /// <summary>Asks the drive a path is on for its name. Not for the UI thread. True when it's called something else now.</summary>
    public static bool Learn(string path)
    {
        if (!OperatingSystem.IsWindows() || path.Length < 2 || path[1] != ':' || ShellIcons.IsNetwork(path)) return false;
        var letter = path[..2];
        string name;
        try
        {
            var d = new DriveInfo(letter + "\\");
            name = d.IsReady && !string.IsNullOrEmpty(d.VolumeLabel) ? $"{d.VolumeLabel} ({letter})" : $"Local Disk ({letter})";
        }
        catch { return false; }
        var before = Title(letter + "\\");
        Known[letter] = name;
        return name != before;
    }
}
