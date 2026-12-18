using Avalonia;

namespace Shellpane.App;

static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        Services.StartupTrace.Mark("Main: the .NET runtime is up");
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
