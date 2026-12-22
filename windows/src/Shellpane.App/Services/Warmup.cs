using Shellpane.App.Views;
using Shellpane.Core.Sftp;
using Shellpane.Core.Transfer;

namespace Shellpane.App.Services;

/// <summary>
/// Work the first window needs that doesn't need the UI thread, started from Main while Avalonia is still setting itself
/// up: the database, the home folder's listing, Windows' icons, the sidebar's drives and shares, and opening the
/// libraries that are about to be loaded. Not used in tests: everything falls back to doing its own work.
/// </summary>
static class Warmup
{
    static Task<AppServices>? _services;
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task<List<FileEntry>>> Listed = new();
    static string _homePath = "";
    static bool _done;

    /// <summary>What the sidebar asks Windows for, once it's known.</summary>
    public static Task<SidebarFacts>? Sidebar { get; private set; }

    public static void Begin()
    {
        OpenLibraries();
        _services = Task.Run(() => StartupTrace.Time("services (database, settings), in the background", () =>
        {
            var services = AppServices.Create();
            // The folders the panes were on last time, read while the window is made.
            foreach (var folder in PaneMemory.LocalFolders(services.Settings))
                if (folder.Length > 0 && !ShellIcons.IsNetwork(folder)) Read(folder);
            return services;
        }));
        Sidebar = Task.Run(() => StartupTrace.Time("drives and shares, in the background", () => SidebarFacts.Ask(Shellpane.Core.Shares.NetworkShares.ForThisSystem())));
        _homePath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Read(_homePath);
        _ = Task.Run(async () =>
        {
            var icons = SidebarFacts.QuickAccess().Select(q => ShellIcons.PrepareLocal(q.Path, true)).ToList();
            icons.Add(ShellIcons.PrepareLocal(_homePath, true));
            icons.Add(ShellIcons.PrepareStock(ShellIcons.Stock.ThisPC));
            icons.Add(ShellIcons.PrepareStock(ShellIcons.Stock.NetworkDrive));
            if (OperatingSystem.IsWindows()) icons.AddRange(Directory.GetLogicalDrives().Select(d => ShellIcons.PrepareLocal(d, true)));
            await Task.WhenAll(icons).ConfigureAwait(false);
            StartupTrace.Mark("sidebar icons read, in the background");
        });
    }

    static void Read(string folder) => Listed.GetOrAdd(folder, path => Task.Run(async () =>
    {
        var entries = await LocalOps.Shared.ListAsync(path).ConfigureAwait(false);
        DriveNames.Learn(path);
        entries.Sort(RowComparer.Listed);
        await ShellIcons.PrepareAsync(entries).ConfigureAwait(false);
        StartupTrace.Mark("a folder listed, in the background");
        return entries;
    }));

    public static AppServices Services() => _services?.GetAwaiter().GetResult() ?? AppServices.Create();

    /// <summary>The first listing of the folders the window opens with; null for anything else.</summary>
    public static Task<List<FileEntry>>? Listing(Location location, string path) =>
        location is Location.Local && !_done && Listed.TryGetValue(path, out var first) && !first.IsFaulted ? Copy(first) : null;

    static async Task<List<FileEntry>> Copy(Task<List<FileEntry>> listing) => [.. await listing];

    /// <summary>The window is up: from here on, folders are read afresh.</summary>
    public static void Done()
    {
        _done = true;
        Listed.Clear();
        Sidebar = null;
        _services = null;
    }

    /// <summary>
    /// The first time a new build runs, antivirus reads each library before Windows may load it, and libraries load one
    /// after another. Opening them side by side first means they're checked at the same time.
    /// </summary>
    static void OpenLibraries()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            foreach (var file in Directory.EnumerateFiles(AppContext.BaseDirectory, "*.dll"))
            {
                // Windows trusts the .NET runtime's own files (they're signed by Microsoft).
                var name = Path.GetFileName(file.AsSpan());
                if (name.StartsWith("System.") || name.StartsWith("Microsoft.") || name.StartsWith("api-ms")) continue;
                ThreadPool.UnsafeQueueUserWorkItem(static path =>
                {
                    try
                    {
                        using var handle = File.OpenHandle(path);
                        Span<byte> start = stackalloc byte[512];
                        RandomAccess.Read(handle, start, 0);
                    }
                    catch { }  // whoever loads it says what's wrong
                }, file, preferLocal: false);
            }
        }
        catch { }
    }
}
