using Avalonia;

namespace Shellpane.App;

static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        Services.StartupTrace.Mark("Main: the .NET runtime is up");
        Services.Warmup.Begin();
        // The real app only: in tests an error should fail the test, not become a message on screen. (The dispatcher
        // hook itself waits for App.Initialize: touching the dispatcher before Avalonia is set up breaks its main loop.)
        Services.CrashGuard.Enable();
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
#if WINDOWS_ONLY
            // Windows builds leave out the other systems' libraries and the Inter font (Windows has its own UI font).
            .UseWin32()
            .UseSkia()
#else
            .UsePlatformDetect()
            .WithInterFont()
#endif
            .LogToTrace();
}
