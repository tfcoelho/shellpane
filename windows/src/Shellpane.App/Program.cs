using Avalonia;

namespace Shellpane.App;

static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        Services.StartupTrace.Mark("Main: the .NET runtime is up");
        // The real app only: in tests an error should fail the test, not become a message on screen.
        Services.CrashGuard.Install();
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
