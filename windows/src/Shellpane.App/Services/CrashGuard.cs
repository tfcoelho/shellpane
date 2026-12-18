using Avalonia.Threading;

namespace Shellpane.App.Services;

/// <summary>
/// The safety net: an error in one action (a click, a key, a background job) is written to a log and shown, and the app
/// carries on, instead of the whole window disappearing. The log is %LOCALAPPDATA%\Shellpane\crash.log.
/// </summary>
public static class CrashGuard
{
    public static string LogPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) is { Length: > 0 } local ? local : Path.GetTempPath(),
        "Shellpane", "crash.log");

    static DateTime _lastShown;

    static bool _enabled, _hooked;

    /// <summary>From Main, before Avalonia starts: background errors are logged from here on.</summary>
    public static void Enable()
    {
        _enabled = true;
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log("background task", e.Exception);
            e.SetObserved();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            // Past saving at this point (a background thread failed), but at least it's on record.
            if (e.ExceptionObject is Exception ex) Log(e.IsTerminating ? "fatal" : "background thread", ex);
        };
    }

    /// <summary>From App.Initialize, once Avalonia is set up: errors on the UI thread are caught and the app keeps running.</summary>
    public static void InstallDispatcherHook()
    {
        if (!_enabled || _hooked) return;
        _hooked = true;
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            Log("UI", e.Exception);
            e.Handled = true;  // keep the app running
            Tell(e.Exception);
        };
    }

    /// <summary>Every error the safety net caught (tests fail on these).</summary>
    public static event Action<string, Exception>? Caught;

    public static void Log(string where, Exception e)
    {
        Caught?.Invoke(where, e);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            var version = typeof(CrashGuard).Assembly.GetName().Version?.ToString(3);
            File.AppendAllText(LogPath, $"=== {DateTime.Now:yyyy-MM-dd HH:mm:ss} · Shellpane {version} · {Environment.OSVersion} · {where}{Environment.NewLine}{e}{Environment.NewLine}{Environment.NewLine}");
            // Keep it from growing without end.
            var info = new FileInfo(LogPath);
            if (info.Length > 2_000_000) File.WriteAllText(LogPath, File.ReadAllText(LogPath)[^1_000_000..]);
        }
        catch { }
    }

    /// <summary>Runs a fire-and-forget step, logging (not crashing on) whatever it throws.</summary>
    public static async void Run(Func<Task> step, string what)
    {
        try { await step(); }
        catch (Exception e)
        {
            Log(what, e);
            Tell(e);
        }
    }

    static void Tell(Exception e)
    {
        // One message at a time, and not a stream of them if something fails repeatedly.
        if ((DateTime.UtcNow - _lastShown).TotalSeconds < 5) return;
        _lastShown = DateTime.UtcNow;
        Dispatcher.UIThread.Post(() => _ = Dialogs.Dialogs.InformAsync("Something went wrong",
            $"{e.Message}\n\nShellpane kept running. The details are in {LogPath}; sending that file with a bug report helps fix it.",
            e.ToString()));
    }
}
