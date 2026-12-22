using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Shellpane.App.Services;
using Shellpane.App.Theme;
using Shellpane.App.Views;

namespace Shellpane.App;

public sealed class App : Application
{
    public override void Initialize()
    {
        StartupTrace.Mark("App.Initialize: Avalonia is up");
        CrashGuard.InstallDispatcherHook();
        Name = "Shellpane";
        var fluent = new FluentTheme();
        // The brand teal as Fluent's accent (selection, default buttons, focus), in both appearances.
        fluent.Palettes[ThemeVariant.Light] = new Avalonia.Themes.Fluent.ColorPaletteResources { Accent = Avalonia.Media.Color.Parse("#0a7564") };
        fluent.Palettes[ThemeVariant.Dark] = new Avalonia.Themes.Fluent.ColorPaletteResources { Accent = Avalonia.Media.Color.Parse("#2b9c88") };
        Styles.Add(fluent);
        Styles.Add(new StyleInclude(new Uri("avares://Shellpane/")) { Source = new Uri("avares://Avalonia.Controls.DataGrid/Themes/Fluent.xaml") });
        Palette.Install(this);
        // Windows' own UI font (Segoe UI Variable on Windows 11, Segoe UI on 10), as in File Explorer; Inter elsewhere.
        if (OperatingSystem.IsWindows())
            Resources["ContentControlThemeFontFamily"] = new Avalonia.Media.FontFamily("Segoe UI Variable Text, Segoe UI, $Default");
        Styles.Add(Palette.ExtraStyles());
        RequestedThemeVariant = ThemeVariant.Default;  // follows Windows' light or dark mode
        StartupTrace.Mark("themes and styles loaded");
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var services = StartupTrace.Time("waited for services", Warmup.Services);
            var window = StartupTrace.Time("main window built", () => new MainWindow(services));
            window.Opened += (_, _) =>
            {
                StartupTrace.Mark("window opened");
                Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
                {
                    StartupTrace.Mark("first idle (on screen)");
                    StartupTrace.Ready();
                    Warmup.Done();
                    if (!StartupTrace.ExitWhenStarted)
                    {
                        _ = Task.Run(() => { StartupTrace.Save(); services.Housekeeping(); });
                        return;
                    }
                    await Task.Delay(1500);
                    StartupTrace.Mark("1.5 s later");
                    StartupTrace.Save();
                    desktop.Shutdown();
                }, Avalonia.Threading.DispatcherPriority.ApplicationIdle);
            };
            desktop.MainWindow = window;
            desktop.ShutdownMode = Avalonia.Controls.ShutdownMode.OnMainWindowClose;
            desktop.ShutdownRequested += (_, _) => services.Shutdown();
        }
        base.OnFrameworkInitializationCompleted();
    }
}
