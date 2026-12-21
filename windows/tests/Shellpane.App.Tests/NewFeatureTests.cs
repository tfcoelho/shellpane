using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Shellpane.App.Dialogs;
using Shellpane.App.Services;
using Shellpane.App.Views;
using Shellpane.Core.Shares;
using Shellpane.Core.Storage;
using Xunit;

namespace Shellpane.App.Tests;

public class NewFeatureTests
{
    static void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    static void Click(MenuItem m) => m.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
    static MenuItem Entry(IEnumerable<object?> items, string header) => items.OfType<MenuItem>().First(m => m.Header as string == header);

    static string Project()
    {
        var root = Ui.TempDir();
        foreach (var p in new[] { "README.md", "docs/report-2024.pdf", "docs/old/report-draft.txt", "src/app.c", "src/deep/report.md" })
        {
            var full = Path.Combine(root, p.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, "x");
        }
        Directory.CreateDirectory(Path.Combine(root, "reports"));
        return root;
    }

    [AvaloniaFact]
    public async Task RightClickingATabOffersFavoriteFolders()
    {
        var root = Project();
        var app = AppServices.CreateInMemory();
        app.Bookmarks.Add(Place.ThisPC, Path.Combine(root, "docs"), "Docs");
        var w = new MainWindow(app) { Width = 1200, Height = 700 };
        w.Show();
        var pane = w.ActivePane;
        await pane.NavigateAsync(Location.ThisPC, root);
        pane.NewTab(Location.ThisPC, Path.Combine(root, "src"));
        await Ui.Until(() => pane.CurrentPath.EndsWith("src"));

        // On the first tab (the project folder): add it, then open Docs from the list in that tab.
        var menu = pane.TabMenu(0);
        var items = menu.ItemsSource!.Cast<object?>().ToList();
        Click(Entry(items, "Add to Favorites"));
        await Ui.Until(() => app.Bookmarks.All().Count == 2, what: "the new favorite");
        var again = pane.TabMenu(0).ItemsSource!.Cast<object?>().ToList();
        Assert.Contains(again, i => i is MenuItem { Header: "Remove from Favorites" });
        var favorites = Entry(again, "Favorites").ItemsSource!.Cast<object?>().ToList();
        Assert.Equal(["Docs", Path.GetFileName(root)], favorites.OfType<MenuItem>().Select(m => m.Header as string));
        Click(Entry(favorites, "Docs"));
        await Ui.Until(() => pane.CurrentPath == Path.Combine(root, "docs") && pane.CurrentTabIndex == 0, what: "Docs in the first tab");
        Assert.Equal(2, pane.TabCount);

        // Close Other Tabs and Duplicate Tab.
        Click(Entry(pane.TabMenu(0).ItemsSource!.Cast<object?>(), "Close Other Tabs"));
        await Ui.Settle();
        Assert.Equal(1, pane.TabCount);
        Click(Entry(pane.TabMenu(0).ItemsSource!.Cast<object?>(), "Duplicate Tab"));
        await Ui.Settle();
        Assert.Equal(2, pane.TabCount);

        // What it looks like, opened from a real right-click on the tab.
        var tab = pane.GetVisualDescendants().OfType<Button>().First(b => b.ContextMenu == null && b.Content is StackPanel sp &&
                     sp.Children.OfType<TextBlock>().Any(t => t.Text == "docs"));
        tab.RaiseEvent(new ContextRequestedEventArgs());
        await Ui.Settle(300);
        Ui.Shot(w, "tab-menu");
        await Ui.Finish(w);
    }

    [AvaloniaFact]
    public async Task FavoritesAreEasyToFind()
    {
        var root = Project();
        var app = AppServices.CreateInMemory();
        var w = new MainWindow(app) { Width = 1200, Height = 700 };
        w.Show();
        var pane = w.ActivePane;
        await pane.NavigateAsync(Location.ThisPC, Path.Combine(root, "docs"));
        await Ui.Settle();

        // With none yet, the sidebar still has a Favorites section that says how to add one.
        IEnumerable<TextBlock> Texts() => w.GetVisualDescendants().OfType<TextBlock>();
        Assert.Contains(Texts(), t => t.Text == "Favorites");
        Assert.Contains(Texts(), t => t.Text?.Contains("Ctrl+D") == true);

        // The star in the address bar adds this folder; the sidebar and the command bar's Favorites menu list it.
        Button Star() => pane.GetVisualDescendants().OfType<Button>().Single(b => (ToolTip.GetTip(b) as string)?.Contains("Favorites (Ctrl+D)") == true);
        Assert.StartsWith("Add", ToolTip.GetTip(Star()) as string);
        Click(Star());
        await Ui.Until(() => app.Bookmarks.All().Count == 1, what: "the favorite from the star");
        await Ui.Until(() => (ToolTip.GetTip(Star()) as string)!.StartsWith("Remove"), what: "the star filled in");
        await Ui.Until(() => w.GetVisualDescendants().OfType<Button>().Any(b => ToolTip.GetTip(b) as string == Path.Combine(root, "docs")), what: "docs in the sidebar");
        var menu = pane.FavoritesMenu().ItemsSource!.Cast<object?>().ToList();
        Assert.Contains(menu, i => i is MenuItem { Header: "docs" });
        Ui.Shot(w, "favorites");

        // The command bar has a Favorites button.
        Assert.Contains(w.GetVisualDescendants().OfType<Button>(), b => b.Content is StackPanel sp && sp.Children.OfType<TextBlock>().Any(t => t.Text == "Favorites"));

        // Clicking the star again takes it out.
        Click(Star());
        await Ui.Until(() => app.Bookmarks.All().Count == 0, what: "the favorite removed");
        await Ui.Finish(w);
    }

    [AvaloniaFact]
    public async Task ARealRightClickOnATabOpensItsMenu()
    {
        var root = Project();
        var app = AppServices.CreateInMemory();
        var w = new MainWindow(app) { Width = 1200, Height = 700 };
        w.Show();
        // Right-click a tab in the pane that isn't active, with the right mouse button as a person would.
        var pane = w.Area.Ordered.Last();
        await pane.NavigateAsync(Location.ThisPC, Path.Combine(root, "docs"));
        await Ui.Settle();
        Assert.NotSame(pane, w.ActivePane);
        var tab = pane.GetVisualDescendants().OfType<Button>().First(b => b.Content is StackPanel sp && sp.Children.OfType<TextBlock>().Any(t => t.Text == "docs"));
        var at = tab.TranslatePoint(new Point(tab.Bounds.Width / 2, tab.Bounds.Height / 2), w)!.Value;
        w.MouseMove(at);
        w.MouseDown(at, MouseButton.Right);
        w.MouseUp(at, MouseButton.Right);
        await Ui.Settle(300);
        var open = w.GetVisualDescendants().Concat(TopLevel.GetTopLevel(w)!.GetVisualDescendants()).OfType<MenuItem>().ToList();
        var popups = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(w).OfType<Avalonia.Controls.Primitives.Popup>().Where(p => p.IsOpen).ToList();
        Assert.True(popups.Count > 0 || open.Any(m => m.Header as string == "Add to Favorites"), "no menu after a right-click on the tab");
        await Ui.Finish(w);
    }

    [AvaloniaFact]
    public async Task MouseSideButtonsGoBackAndForward()
    {
        var root = Project();
        var app = AppServices.CreateInMemory();
        var w = new MainWindow(app) { Width = 1200, Height = 700 };
        w.Show();
        var pane = w.ActivePane;
        await pane.NavigateAsync(Location.ThisPC, root);
        await pane.NavigateAsync(Location.ThisPC, Path.Combine(root, "docs"));
        await Ui.Settle();
        var inList = pane.Grid.TranslatePoint(new Avalonia.Point(150, 200), w)!.Value;

        // The back button on the side of the mouse, then forward.
        w.MouseDown(inList, MouseButton.XButton1);
        w.MouseUp(inList, MouseButton.XButton1);
        await Ui.Until(() => pane.CurrentPath == root, what: "back with the mouse");
        w.MouseDown(inList, MouseButton.XButton2);
        w.MouseUp(inList, MouseButton.XButton2);
        await Ui.Until(() => pane.CurrentPath == Path.Combine(root, "docs"), what: "forward with the mouse");

        // Over the other pane, they go back in that pane.
        var other = w.Area.Ordered.Last();
        await other.NavigateAsync(Location.ThisPC, Path.Combine(root, "src"));
        await Ui.Settle();
        var inOther = other.Grid.TranslatePoint(new Avalonia.Point(150, 200), w)!.Value;
        w.MouseDown(inOther, MouseButton.XButton1);
        w.MouseUp(inOther, MouseButton.XButton1);
        await Ui.Until(() => !other.CurrentPath.EndsWith("src"), what: "back in the other pane");
        Assert.Equal(Path.Combine(root, "docs"), pane.CurrentPath);

        // Alt+Left works with the cursor in the search box too, and so does the Browser Back key some mice send.
        w.PaneActivated(pane);
        pane.StartFind();
        w.KeyPressQwerty(PhysicalKey.ArrowLeft, RawInputModifiers.Alt);
        await Ui.Until(() => pane.CurrentPath == root, what: "Alt+Left from the search box");
        await pane.NavigateAsync(Location.ThisPC, Path.Combine(root, "src"));
        pane.FocusList();
        w.KeyPress(Key.BrowserBack, RawInputModifiers.None, PhysicalKey.None, null);
        await Ui.Until(() => pane.CurrentPath == root, what: "the Browser Back key");
        await Ui.Finish(w);
    }

    [AvaloniaFact]
    public async Task CtrlFOnThisPCSearchesEveryDrive()
    {
        // This PC (the list of drives) is Windows only. A folder outside the hidden AppData, so a normal search reaches it.
        var outside = Environment.GetEnvironmentVariable("RUNNER_TEMP");
        if (!OperatingSystem.IsWindows() || outside == null) return;
        var name = $"zebra-{Guid.NewGuid():N}.txt";
        var dir = Path.Combine(outside, "this-pc-search");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, name), "x");

        var app = AppServices.CreateInMemory();
        var w = new MainWindow(app) { Width = 1200, Height = 700 };
        w.Show();
        var pane = w.ActivePane;
        await pane.NavigateAsync(Location.ThisPC, "");
        Assert.True(pane.IsThisPCRoot);
        var shown = 0;
        void Count(DialogWindow _) => shown++;
        Dialogs.Dialogs.Showing += Count;
        pane.FocusList();
        w.KeyPressQwerty(PhysicalKey.F, RawInputModifiers.Control);
        await Ui.Settle();
        Dialogs.Dialogs.Showing -= Count;
        Assert.Equal(0, shown);  // no "open a drive first"
        w.KeyTextInput(name);
        w.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        await Ui.Until(() => pane.Rows.Any(r => r.Name == name), 180_000, what: "the file, found from This PC");
        var row = pane.Rows.First(r => r.Name == name);
        Assert.Equal(Path.GetDirectoryName(Path.Combine(dir, name)), row.Folder, ignoreCase: true);
        Ui.Shot(w, "windows-this-pc-search");
        pane.ExitSearch();
        await Ui.Finish(w);
    }

    [AvaloniaFact]
    public async Task CtrlFFindsInSubfoldersAndEscGoesBack()
    {
        var root = Project();
        var app = AppServices.CreateInMemory();
        var w = new MainWindow(app) { Width = 1200, Height = 700 };
        w.Show();
        var pane = w.ActivePane;
        await pane.NavigateAsync(Location.ThisPC, root);
        pane.FocusList();
        w.KeyPressQwerty(PhysicalKey.F, RawInputModifiers.Control);
        await Ui.Settle();
        w.KeyTextInput("report");
        w.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        await Ui.Until(() => pane.Rows.Count == 4 && !pane.IsSearching == false, what: "search results");
        await Ui.Settle(300);
        Assert.Equal(["reports", "report-2024.pdf", "report-draft.txt", "report.md"], pane.Rows.Select(r => r.Name));
        Assert.Equal("(here)", pane.Rows[0].Folder);
        Assert.Equal(Path.Combine("src", "deep"), pane.Rows[3].Folder);
        Ui.Shot(w, "find");

        // Copying a result to the other pane works like any file.
        var other = w.Area.Ordered.Last();
        var dest = Ui.TempDir();
        await other.NavigateAsync(Location.ThisPC, dest);
        pane.FocusList();
        pane.Select("report.md");
        w.KeyPressQwerty(PhysicalKey.C, RawInputModifiers.Control);
        await Ui.Settle();
        w.PaneActivated(other);
        await other.PasteFromBarAsync();
        await Ui.Until(() => File.Exists(Path.Combine(dest, "report.md")), what: "the copy of a search result");
        w.PaneActivated(pane);

        // Esc goes back to the folder's listing.
        pane.FocusList();
        w.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        await Ui.Until(() => !pane.IsSearching && pane.Rows.Any(r => r.Name == "README.md"), what: "the listing");

        // Enter on a folder found by a search opens it.
        await pane.RunSearchAsync("old");
        await Ui.Until(() => pane.Rows.Count == 1);
        pane.Select("old");
        pane.FocusList();
        w.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        await Ui.Until(() => pane.CurrentPath.EndsWith("old") && !pane.IsSearching, what: "the found folder");
        await Ui.Finish(w);
    }

    [AvaloniaFact]
    public async Task NetworkSharesCanBeMappedOpenedAndDisconnected()
    {
        var shares = new MemoryNetworkShares();
        shares.Add(new NetworkShare("Z:", @"\\nas\media", true, true));
        shares.Add(new NetworkShare("Y:", @"\\nas\backups", false, true));
        shares.Add(new NetworkShare("S:", @"\\sshfs\deploy@web1", true, false));
        shares.NeedingLogin.Add(@"\\office\finance");
        var app = AppServices.CreateInMemory();
        app.Shares = shares;
        var w = new MainWindow(app) { Width = 1200, Height = 700 };
        w.Show();
        var sidebar = w.GetVisualDescendants().OfType<Sidebar>().First();
        // Shares are looked up in the background, so the sidebar never waits for a slow network.
        await Ui.Until(() => sidebar.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "media on nas (Z:)"), what: "the shares");
        Assert.Contains(sidebar.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Network");
        await Ui.Settle(200);
        Ui.Shot(w, "shares-sidebar");

        // Map a share that needs a login: the dialog asks for one, then connects.
        DialogWindow? dialog = null;
        Action<DialogWindow> grab = d => dialog ??= d;
        Dialogs.Dialogs.Showing += grab;
        var mapping = w.MapShareAsync();
        await Ui.Until(() => dialog is ShareDialog);
        var form = (ShareDialog)dialog!;
        var boxes = form.GetVisualDescendants().OfType<TextBox>().ToList();
        boxes[0].Text = "smb://office/finance";
        await Ui.Settle();
        Ui.Shot(form, "map-drive");
        Click(form.DefaultButton!);
        await Ui.Until(() => form.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text?.Contains("didn't accept the login") == true), what: "the login error");
        Assert.True(form.GetVisualDescendants().OfType<CheckBox>().Single(c => (c.Content as string)!.StartsWith("Use a different")).IsChecked);
        form.GetVisualDescendants().OfType<TextBox>().First(b => b.Watermark?.ToString()!.Contains("DOMAIN") == true).Text = "me";
        form.GetVisualDescendants().OfType<TextBox>().First(b => b.PasswordChar == '•').Text = "secret";
        dialog = null;
        Click(form.DefaultButton!);
        await Ui.Until(() => shares.List().Any(s => s.RemotePath == @"\\office\finance"), what: "the mapped share");
        Assert.Equal("X:", shares.List().Single(s => s.RemotePath == @"\\office\finance").DriveLetter);
        await Ui.Until(() => dialog != null || mapping.IsCompleted);  // opening X:\ fails on this test machine; fine
        if (dialog != null) dialog.Close();
        await mapping;
        Dialogs.Dialogs.Showing -= grab;

        // Disconnect asks, and asks again if files are open.
        shares.Busy.Add(@"\\nas\media");
        var answers = new Queue<string>(["Disconnect", "Disconnect Anyway"]);
        Action<DialogWindow> answer = d =>
        {
            var label = answers.Dequeue();
            Avalonia.Threading.Dispatcher.UIThread.Post(() => Click(d.GetVisualDescendants().OfType<Button>().First(b => b.Content as string == label)));
        };
        Dialogs.Dialogs.Showing += answer;
        await w.DisconnectShareAsync(shares.List().Single(s => s.DriveLetter == "Z:"));
        Dialogs.Dialogs.Showing -= answer;
        Assert.DoesNotContain(shares.List(), s => s.DriveLetter == "Z:");
        Assert.Empty(answers);
        await Ui.Finish(w);
    }
}
