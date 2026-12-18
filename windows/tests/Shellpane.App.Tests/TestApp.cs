using Avalonia;
using Avalonia.Headless;
using Avalonia.Threading;

[assembly: AvaloniaTestApplication(typeof(Shellpane.App.Tests.TestAppBuilder))]

namespace Shellpane.App.Tests;

public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
        .WithInterFont();
}

static class Ui
{
    /// <summary>Lets the UI and background work run until <paramref name="done"/> holds.</summary>
    public static async Task Until(Func<bool> done, int timeoutMs = 15000, string? what = null)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!done())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("Timed out waiting for " + (what ?? "the UI"));
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(20);
        }
        Dispatcher.UIThread.RunJobs();
    }

    public static async Task Settle(int ms = 150)
    {
        var end = DateTime.UtcNow.AddMilliseconds(ms);
        while (DateTime.UtcNow < end) { Dispatcher.UIThread.RunJobs(); await Task.Delay(15); }
    }

    public static string ShotDir
    {
        get
        {
            var dir = Environment.GetEnvironmentVariable("SHELLPANE_SCREENSHOTS") ?? Path.Combine(AppContext.BaseDirectory, "screenshots");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static void Shot(Avalonia.Controls.TopLevel window, string name)
    {
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        var frame = window.CaptureRenderedFrame();
        frame?.Save(Path.Combine(ShotDir, name + ".png"));
    }

    /// <summary>
    /// Ends a test tidily: menus and extra windows closed, the app's background work stopped, and whatever was still
    /// queued run now, inside this test, rather than spilling into the next test's fresh Avalonia.
    /// </summary>
    public static async Task Finish(Avalonia.Controls.Window w, Shellpane.App.Services.AppServices? app = null)
    {
        foreach (var popup in Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(w).OfType<Avalonia.Controls.ContextMenu>().ToList()) popup.Close();
        foreach (var owned in w.OwnedWindows.ToList()) owned.Close();
        (app ?? (w as Shellpane.App.Views.MainWindow)?.App)?.Shutdown();
        w.Close();
        await Settle(250);
    }

    public static string TempDir() => Directory.CreateTempSubdirectory("shellpane-ui").FullName;
}
