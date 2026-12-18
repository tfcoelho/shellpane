using System.Diagnostics;

namespace Shellpane.App.Services;

/// <summary>
/// How long each part of opening the app takes, from the moment Windows started the process. Off unless
/// SHELLPANE_STARTUP_TRACE names a file to write; with SHELLPANE_EXIT_AFTER_START=1 the app closes itself once it's
/// on screen and idle (for timing it on a build machine).
/// </summary>
public static class StartupTrace
{
    static readonly string? File = Environment.GetEnvironmentVariable("SHELLPANE_STARTUP_TRACE");
    static readonly List<string> Lines = [];
    static readonly DateTime ProcessStart = SafeStart();

    public static bool Enabled => File != null;
    public static bool ExitWhenStarted => Environment.GetEnvironmentVariable("SHELLPANE_EXIT_AFTER_START") == "1";

    static DateTime SafeStart()
    {
        try { return Process.GetCurrentProcess().StartTime; } catch { return DateTime.Now; }
    }

    public static void Mark(string what)
    {
        if (File == null) return;
        var ms = (DateTime.Now - ProcessStart).TotalMilliseconds;
        lock (Lines) Lines.Add($"{ms,8:0} ms  {what}");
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
        try { lock (Lines) System.IO.File.WriteAllLines(File, Lines); } catch { }
    }
}
