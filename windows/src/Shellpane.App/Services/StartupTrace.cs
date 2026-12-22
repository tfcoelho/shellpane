using System.Diagnostics;

namespace Shellpane.App.Services;

/// <summary>
/// How long each part of opening the app takes, from the moment Windows started the process. Off unless
/// SHELLPANE_STARTUP_TRACE names a file to write; with SHELLPANE_EXIT_AFTER_START=1 the app closes itself once it's
/// on screen and idle (for timing it on a build machine).
/// </summary>
public static class StartupTrace
{
    /// <summary>Where the last launch's timings go: SHELLPANE_STARTUP_TRACE, else %LOCALAPPDATA%\Shellpane\startup.log.</summary>
    static readonly string? File = Environment.GetEnvironmentVariable("SHELLPANE_STARTUP_TRACE") ?? DefaultPath();

    static string? DefaultPath()
    {
        try
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return string.IsNullOrEmpty(local) ? null : Path.Combine(local, "Shellpane", "startup.log");
        }
        catch { return null; }
    }

    public static string? LogPath => File;

    /// <summary>How long the window took to be on screen and usable, once known.</summary>
    public static TimeSpan? TimeToReady => _ready is DateTime at ? at - ProcessStart.Value : null;
    static DateTime? _ready;

    public static string Text
    {
        get { return string.Join(Environment.NewLine, Written()); }
    }

    public static void Ready()
    {
        _ready = DateTime.UtcNow;
        Mark("ready");
    }

    // Only the moments are noted while the app opens; working out the rest (when Windows started the process, which
    // build this is) waits until someone reads it.
    static readonly List<(DateTime At, string What)> Lines = [];
    static readonly Lazy<DateTime> ProcessStart = new(SafeStart);

    static List<string> Written()
    {
        List<(DateTime At, string What)> lines;
        lock (Lines) lines = [.. Lines];
        var text = lines.Select(l => $"{(l.At - ProcessStart.Value).TotalMilliseconds,8:0} ms  {l.What}").ToList();
        text.Insert(0, $"Shellpane {BuildInfo.Describe}");
        return text;
    }

    public static bool Enabled => File != null;
    public static bool ExitWhenStarted => Environment.GetEnvironmentVariable("SHELLPANE_EXIT_AFTER_START") == "1";

    static DateTime SafeStart()
    {
        try { return Process.GetCurrentProcess().StartTime.ToUniversalTime(); } catch { return DateTime.UtcNow; }
    }

    public static void Mark(string what)
    {
        if (File == null) return;
        var now = DateTime.UtcNow;
        lock (Lines) Lines.Add((now, what));
    }

    /// <summary>Times one step: Mark at the end with how long it took.</summary>
    public static T Time<T>(string what, Func<T> step)
    {
        if (File == null) return step();
        var sw = Stopwatch.StartNew();
        var result = step();
        Mark($"{what} ({sw.ElapsedMilliseconds} ms)");
        return result;
    }

    public static void Time(string what, Action step) => Time(what, () => { step(); return 0; });

    public static void Save()
    {
        if (File == null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(File)!);
            System.IO.File.WriteAllLines(File, Written());
        }
        catch { }
    }
}

/// <summary>
/// Off unless SHELLPANE_KEY_TRACE names a file: then each key the window sees, and what Find did with it, is appended
/// there (for checking keyboard shortcuts with real key presses on a build machine).
/// </summary>
public static class KeyTrace
{
    static readonly string? File = Environment.GetEnvironmentVariable("SHELLPANE_KEY_TRACE");

    public static bool Enabled => File != null;

    public static void Log(string what)
    {
        if (File == null) return;
        try { System.IO.File.AppendAllText(File, $"{DateTime.Now:HH:mm:ss.fff}  {what}{Environment.NewLine}"); } catch { }
    }
}
