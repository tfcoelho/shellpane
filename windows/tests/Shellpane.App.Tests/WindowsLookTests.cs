using Avalonia.Headless.XUnit;
using Shellpane.App.Services;
using Shellpane.App.Views;
using Shellpane.Core.Storage;
using Xunit;

namespace Shellpane.App.Tests;

/// <summary>
/// Windows' own icons, type names and fonts. On Windows (the CI runner) these check the real shell and save screenshots of
/// the real rendering; elsewhere Windows' shell isn't there, so they check the fallbacks.
/// </summary>
public class WindowsLookTests
{
    [AvaloniaFact]
    public void FileTypesGetWindowsIconsAndNames()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Null(ShellIcons.ForName("a.txt", false));
            Assert.Null(ShellIcons.TypeName("a.txt", false));
            return;
        }
        var txt = ShellIcons.ForName("notes.txt", false);
        Assert.NotNull(txt);
        Assert.True(txt!.PixelSize.Width >= 16);
        Assert.NotNull(ShellIcons.ForName("folder", true));
        Assert.False(string.IsNullOrEmpty(ShellIcons.TypeName("notes.txt", false)));
        Assert.False(string.IsNullOrEmpty(ShellIcons.TypeName("x", true)));
        Assert.NotNull(ShellIcons.ForLocal(Environment.GetFolderPath(Environment.SpecialFolder.Windows)[..3], true));  // C:\
        Assert.NotNull(ShellIcons.ForStock(ShellIcons.Stock.ThisPC));
        Assert.NotNull(ShellIcons.ForLocal(Environment.ProcessPath!, false));  // an .exe: its own icon
    }

    [AvaloniaFact]
    public async Task WindowsScreenshots()
    {
        var root = Ui.TempDir();
        foreach (var name in new[] { "Budget 2026.xlsx", "Notes.txt", "Report.pdf", "photo.jpg", "setup.zip", "index.html", "script.ps1", "data.json", "song.mp3" })
            File.WriteAllBytes(Path.Combine(root, name), new byte[3000]);
        Directory.CreateDirectory(Path.Combine(root, "Projects"));
        Directory.CreateDirectory(Path.Combine(root, "Archive"));
        var app = AppServices.CreateInMemory();
        app.Favorites.Save(new Favorite { Name = "Production web", Host = "web1.example.com", Colour = "green" });
        app.Bookmarks.Add(Place.ThisPC, root, "Work");
        var w = new MainWindow(app) { Width = 1366, Height = 768 };
        w.Show();
        await w.ActivePane.NavigateAsync(Location.ThisPC, root);
        await w.Area.Ordered.Last().NavigateAsync(Location.ThisPC, Services.LocalOpsRoot());
        w.ActivePane.FocusList();
        w.ActivePane.Select("Notes.txt");
        await Ui.Settle(600);
        Ui.Shot(w, "windows-main");
        var menu = w.ActivePane.TabMenu(0);
        menu.Open(w.ActivePane);
        await Ui.Settle(300);
        Ui.Shot(w, "windows-tab-menu");
        menu.Close();
        await Ui.Finish(w);
    }
}

static class Services
{
    /// <summary>This PC (the drives) on Windows, "/" elsewhere.</summary>
    public static string LocalOpsRoot() => Shellpane.Core.Transfer.LocalOps.Root;
}
