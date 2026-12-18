using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Shellpane.App.Dialogs;
using Shellpane.App.Services;
using Shellpane.App.Views;
using Shellpane.Core.Storage;
using Xunit;

namespace Shellpane.App.Tests;

public class MainWindowTests
{
    static string Sample()
    {
        var root = Ui.TempDir();
        Directory.CreateDirectory(Path.Combine(root, "src"));
        Directory.CreateDirectory(Path.Combine(root, "docs"));
        Directory.CreateDirectory(Path.Combine(root, "node_modules"));
        File.WriteAllText(Path.Combine(root, "README.md"), "# Readme\n");
        File.WriteAllText(Path.Combine(root, "package.json"), "{}");
        File.WriteAllText(Path.Combine(root, ".env"), "SECRET=1");
        File.WriteAllBytes(Path.Combine(root, "photo 2.jpg"), new byte[48_000]);
        File.WriteAllBytes(Path.Combine(root, "photo 10.jpg"), new byte[1_250_000]);
        File.WriteAllText(Path.Combine(root, "src", "main.c"), "int main(){}");
        return root;
    }

    static (MainWindow Window, AppServices App) Open()
    {
        var app = AppServices.CreateInMemory();
        var w = new MainWindow(app);
        w.Show();
        return (w, app);
    }

    [AvaloniaFact]
    public async Task ListsFoldersFirstInNaturalOrderAndHidesDotfiles()
    {
        var root = Sample();
        var (w, _) = Open();
        var pane = w.ActivePane;
        await pane.NavigateAsync(Location.ThisPC, root);
        await Ui.Until(() => pane.Rows.Count > 0);
        Assert.Equal(["docs", "node_modules", "src", "package.json", "photo 2.jpg", "photo 10.jpg", "README.md"], pane.Rows.Select(r => r.Name));
        w.Close();
    }

    [AvaloniaFact]
    public async Task KeyboardCommandsWork()
    {
        var root = Sample();
        var other = Ui.TempDir();
        var (w, _) = Open();
        var left = w.ActivePane;
        var right = w.Area.Ordered.Last();
        await left.NavigateAsync(Location.ThisPC, root);
        await right.NavigateAsync(Location.ThisPC, other);
        left.FocusList();
        await Ui.Until(() => left.Rows.Count > 0);

        // Enter opens a folder, Backspace comes back to it.
        left.Select("src");
        w.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        await Ui.Until(() => left.CurrentPath.EndsWith("src"));
        Assert.Equal(["main.c"], left.Rows.Select(r => r.Name));
        w.KeyPressQwerty(PhysicalKey.Backspace, RawInputModifiers.None);
        await Ui.Until(() => left.CurrentPath == root);
        Assert.Equal("src", (left.Grid.SelectedItem as FileRow)?.Name);

        // F7 asks for a name and makes the folder.
        Action<DialogWindow> answer = d =>
        {
            var box = d.GetVisualDescendants().OfType<TextBox>().First();
            box.Text = "assets";
            d.DefaultButton!.Command?.Execute(null);
            d.DefaultButton!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        };
        Dialogs.Dialogs.Showing += answer;
        w.KeyPressQwerty(PhysicalKey.F7, RawInputModifiers.None);
        await Ui.Until(() => Directory.Exists(Path.Combine(root, "assets")), what: "the new folder");
        await Ui.Until(() => left.Rows.Any(r => r.Name == "assets"));
        Dialogs.Dialogs.Showing -= answer;

        // Space marks and moves down; F5 copies the marked files to the other pane.
        left.Select("package.json");
        w.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
        w.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
        await Ui.Settle();
        Assert.Equal(["package.json", "photo 2.jpg"], left.Rows.Where(r => r.IsMarked).Select(r => r.Name));
        Action<DialogWindow> confirm = d => d.DefaultButton!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Dialogs.Dialogs.Showing += confirm;
        w.KeyPressQwerty(PhysicalKey.F5, RawInputModifiers.None);
        await Ui.Until(() => File.Exists(Path.Combine(other, "photo 2.jpg")) && File.Exists(Path.Combine(other, "package.json")), what: "the copy");
        Dialogs.Dialogs.Showing -= confirm;
        await Ui.Until(() => right.Rows.Count == 2, what: "the other pane to reload");
        Assert.DoesNotContain(left.Rows, r => r.IsMarked);

        // "/" filters, Esc clears it.
        left.FocusList();
        w.KeyPressQwerty(PhysicalKey.Slash, RawInputModifiers.None);
        w.KeyTextInput("photo");
        await Ui.Until(() => left.Rows.Count == 2, what: "the filter");
        Assert.All(left.Rows, r => Assert.Contains("photo", r.Name));
        w.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        await Ui.Until(() => left.Rows.Count > 2, what: "the filter to clear");

        // Ctrl+H shows hidden files.
        w.KeyPressQwerty(PhysicalKey.H, RawInputModifiers.Control);
        await Ui.Until(() => left.Rows.Any(r => r.Name == ".env"), what: "hidden files");
        w.KeyPressQwerty(PhysicalKey.H, RawInputModifiers.Control);
        await Ui.Until(() => left.Rows.All(r => r.Name != ".env"));

        // Ctrl+\ splits, Ctrl+W closes.
        left.FocusList();
        w.KeyPressQwerty(PhysicalKey.Backslash, RawInputModifiers.Control);
        await Ui.Settle();
        Assert.Equal(3, w.Area.Layout.PaneIds.Count);
        w.KeyPressQwerty(PhysicalKey.W, RawInputModifiers.Control);
        await Ui.Settle();
        Assert.Equal(2, w.Area.Layout.PaneIds.Count);
        w.Close();
    }

    [AvaloniaFact]
    public async Task Screenshots()
    {
        var root = Sample();
        var app = AppServices.CreateInMemory();
        var g = app.Groups.Create("Clients");
        app.Favorites.Save(new Favorite { Name = "Production web", Host = "web1.example.com", Username = "deploy", Colour = "green", GroupId = g.Id });
        app.Favorites.Save(new Favorite { Name = "Staging", Host = "staging.example.com", Colour = "orange", GroupId = g.Id });
        app.Favorites.Save(new Favorite { Name = "Raspberry Pi", Host = "pi.local", Username = "pi", Colour = "pink", Icon = "cylinder" });
        app.Bookmarks.Add(Place.ThisPC, root, "My project");
        var w = new MainWindow(app) { Width = 1280, Height = 760 };
        w.Show();
        await w.ActivePane.NavigateAsync(Location.ThisPC, root);
        await w.Area.Ordered.Last().NavigateAsync(Location.ThisPC, Path.Combine(root, "src"));
        w.ActivePane.FocusList();
        w.ActivePane.Select("photo 10.jpg");
        await Ui.Settle(400);
        Ui.Shot(w, "main-light");
        Avalonia.Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
        await Ui.Settle(400);
        Ui.Shot(w, "main-dark");
        Avalonia.Application.Current!.RequestedThemeVariant = ThemeVariant.Light;

        var form = new ServerForm(app, null);
        _ = form.ShowAsync<object>(w);
        await Ui.Settle(300);
        Ui.Shot(form, "server-form");
        form.Close();
        w.Close();
    }
}
