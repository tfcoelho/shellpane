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
        await Ui.Finish(w);
    }

    static void Click(Button b) => b.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));

    [AvaloniaFact]
    public async Task FileExplorerKeysWork()
    {
        var root = Sample();
        var other = Ui.TempDir();
        var (w, app) = Open();
        var left = w.ActivePane;
        var right = w.Area.Ordered.Last();
        await left.NavigateAsync(Location.ThisPC, root);
        await right.NavigateAsync(Location.ThisPC, other);
        left.FocusList();
        await Ui.Until(() => left.Rows.Count > 0);

        // Enter opens a folder; Backspace goes back, as in Explorer, landing on the folder you came from.
        left.Select("src");
        w.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        await Ui.Until(() => left.CurrentPath.EndsWith("src"));
        Assert.Equal(["main.c"], left.Rows.Select(r => r.Name));
        w.KeyPressQwerty(PhysicalKey.Backspace, RawInputModifiers.None);
        await Ui.Until(() => left.CurrentPath == root && left.Rows.Any(r => r.Name == "README.md"));
        await Ui.Until(() => (left.Grid.SelectedItem as FileRow)?.Name == "src", what: "landing on the folder we came from");

        // Ctrl+Shift+N makes "New folder" and puts its name in edit mode; typing and Enter rename it.
        w.KeyPressQwerty(PhysicalKey.N, RawInputModifiers.Control | RawInputModifiers.Shift);
        await Ui.Until(() => left.Grid.GetVisualDescendants().OfType<TextBox>().Any(t => t.IsFocused), what: "the name to become editable");
        Assert.True(Directory.Exists(Path.Combine(root, "New folder")));
        var box = left.Grid.GetVisualDescendants().OfType<TextBox>().First(t => t.IsFocused);
        Assert.Equal("New folder", box.Text);
        box.Text = "assets";
        w.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        await Ui.Until(() => Directory.Exists(Path.Combine(root, "assets")), what: "the rename");
        await Ui.Until(() => left.Rows.Any(r => r.Name == "assets"));

        // F2 renames in place too, with only the name (not the extension) selected.
        left.FocusList();
        left.Select("package.json");
        await Ui.Settle();
        w.KeyPressQwerty(PhysicalKey.F2, RawInputModifiers.None);
        await Ui.Until(() => left.Grid.GetVisualDescendants().OfType<TextBox>().Any(t => t.IsFocused), what: "F2 rename");
        box = left.Grid.GetVisualDescendants().OfType<TextBox>().First(t => t.IsFocused);
        Assert.Equal("package", box.SelectedText);
        w.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);  // Esc cancels: nothing renamed
        await Ui.Settle();
        Assert.True(File.Exists(Path.Combine(root, "package.json")));

        // Ctrl+C here, Ctrl+V in the other pane copies.
        left.FocusList();
        left.Select("photo 2.jpg");
        await Ui.Settle();
        w.KeyPressQwerty(PhysicalKey.C, RawInputModifiers.Control);
        await Ui.Settle();
        w.PaneActivated(right);
        right.FocusList();
        w.KeyPressQwerty(PhysicalKey.V, RawInputModifiers.Control);
        await Ui.Until(() => File.Exists(Path.Combine(other, "photo 2.jpg")), what: "the paste");

        // F5 refreshes: a file added behind Shellpane's back appears.
        File.WriteAllText(Path.Combine(other, "late.txt"), "x");
        right.FocusList();
        w.KeyPressQwerty(PhysicalKey.F5, RawInputModifiers.None);
        await Ui.Until(() => right.Rows.Any(r => r.Name == "late.txt"), what: "F5 refresh");

        // Ctrl+X then Ctrl+V moves.
        right.Select("late.txt");
        w.KeyPressQwerty(PhysicalKey.X, RawInputModifiers.Control);
        await Ui.Settle();
        w.PaneActivated(left);
        left.FocusList();
        w.KeyPressQwerty(PhysicalKey.V, RawInputModifiers.Control);
        await Ui.Until(() => File.Exists(Path.Combine(root, "late.txt")) && !File.Exists(Path.Combine(other, "late.txt")), what: "the move");

        // Ctrl+H shows hidden files.
        left.FocusList();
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
        await Ui.Finish(w);
    }

    [AvaloniaFact]
    public async Task CommanderKeysWorkWhenChosen()
    {
        var root = Sample();
        var other = Ui.TempDir();
        var (w, app) = Open();
        app.CommanderKeys = true;
        var left = w.ActivePane;
        var right = w.Area.Ordered.Last();
        await left.NavigateAsync(Location.ThisPC, root);
        await right.NavigateAsync(Location.ThisPC, other);
        left.FocusList();
        await Ui.Until(() => left.Rows.Count > 0);

        // Space marks and moves down; F5 copies the marked files to the other pane.
        left.Select("package.json");
        w.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
        w.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
        await Ui.Settle();
        Assert.Equal(["package.json", "photo 2.jpg"], left.Rows.Where(r => r.IsMarked).Select(r => r.Name));
        Action<DialogWindow> confirm = d => Avalonia.Threading.Dispatcher.UIThread.Post(() => Click(d.DefaultButton!));
        Dialogs.Dialogs.Showing += confirm;
        w.KeyPressQwerty(PhysicalKey.F5, RawInputModifiers.None);
        await Ui.Until(() => File.Exists(Path.Combine(other, "photo 2.jpg")) && File.Exists(Path.Combine(other, "package.json")), what: "the copy");
        Dialogs.Dialogs.Showing -= confirm;
        await Ui.Until(() => right.Rows.Count == 2, what: "the other pane to reload");
        Assert.DoesNotContain(left.Rows, r => r.IsMarked);

        // F7 makes a folder; "/" filters and Esc clears it; Backspace goes up.
        w.KeyPressQwerty(PhysicalKey.F7, RawInputModifiers.None);
        await Ui.Until(() => Directory.Exists(Path.Combine(root, "New folder")), what: "F7");
        w.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        left.FocusList();
        w.KeyPressQwerty(PhysicalKey.Slash, RawInputModifiers.None);
        w.KeyTextInput("photo");
        await Ui.Until(() => left.Rows.Count == 2, what: "the filter");
        w.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        await Ui.Until(() => left.Rows.Count > 2, what: "the filter to clear");
        left.FocusList();
        w.KeyPressQwerty(PhysicalKey.Backspace, RawInputModifiers.None);
        await Ui.Until(() => left.CurrentPath == Path.GetDirectoryName(root), what: "Backspace up");
        await Ui.Finish(w);
    }

    [AvaloniaFact]
    public async Task TheAddressBarShowsThePathAsClickableParts()
    {
        var root = Sample();
        var (w, _) = Open();
        var pane = w.ActivePane;
        await pane.NavigateAsync(Location.ThisPC, Path.Combine(root, "src"));
        var crumbs = pane.Crumbs();
        Assert.Equal("src", crumbs[^1].Label);
        Assert.Equal(Path.Combine(root, "src"), crumbs[^1].Path);
        Assert.Equal(root, crumbs[^2].Path);
        // Clicking a part goes there.
        var button = pane.GetVisualDescendants().OfType<Button>().First(b => b.Content is TextBlock { Text: var t } && t == Path.GetFileName(root));
        Click(button);
        await Ui.Until(() => pane.CurrentPath == root, what: "the breadcrumb");
        await Ui.Finish(w);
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
        await Ui.Finish(w);
    }
}
