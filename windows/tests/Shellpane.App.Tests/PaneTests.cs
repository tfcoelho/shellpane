using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Shellpane.App.Dialogs;
using Shellpane.App.Services;
using Shellpane.App.Views;
using Shellpane.Core;
using Shellpane.Core.Storage;
using Xunit;

namespace Shellpane.App.Tests;

/// <summary>What the Mac app does with panes and tabs: picking where to copy, dragging them about, the start page, views, and coming back as they were.</summary>
public class PaneTests
{
    static string Folder(params string[] files)
    {
        var root = Ui.TempDir();
        foreach (var f in files)
        {
            var path = Path.Combine(root, f.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, f);
        }
        return root;
    }

    static (MainWindow Window, AppServices App) Open(AppServices? app = null)
    {
        app ??= AppServices.CreateInMemory();
        var w = new MainWindow(app);
        w.Show();
        return (w, app);
    }

    static Point Center(Visual v, Window w) => v.TranslatePoint(new Point(v.Bounds.Width / 2, v.Bounds.Height / 2), w)!.Value;

    static Button TabButton(PaneView pane, int index) => pane.GetVisualDescendants().OfType<Button>().First(b => b.Tag == pane.Tabs[index]);

    static async Task Load(PaneView pane, string folder)
    {
        await pane.NavigateAsync(Location.ThisPC, folder);
        await Ui.Until(() => pane.CurrentPath == folder && pane.Rows.Count > 0);
    }

    [AvaloniaFact]
    public async Task MiddleClickClosesATab()
    {
        string a = Folder("a.txt"), b = Folder("b.txt"), c = Folder("c.txt");
        var (w, _) = Open();
        var pane = w.ActivePane;
        await Load(pane, a);
        pane.NewTab(Location.ThisPC, b);
        pane.NewTab(Location.ThisPC, c);
        await Ui.Until(() => pane.Rows.Any(r => r.Name == "c.txt"));
        await Ui.Settle();

        // A tab behind the one you're looking at closes without switching to it.
        w.MouseDown(Center(TabButton(pane, 0), w), MouseButton.Middle);
        w.MouseUp(Center(TabButton(pane, 0), w), MouseButton.Middle);
        Assert.Equal([b, c], pane.Tabs.Select(t => t.Path));
        Assert.Equal(c, pane.CurrentPath);

        // So does the one in front; the last one takes its pane with it.
        await Ui.Settle();
        var p = Center(TabButton(pane, 1), w);
        w.MouseDown(p, MouseButton.Middle);
        w.MouseUp(p, MouseButton.Middle);
        await Ui.Until(() => pane.CurrentPath == b && pane.Rows.Any(r => r.Name == "b.txt"));
        Assert.Equal(2, w.Area.Panes.Count);
        await Ui.Settle();
        p = Center(TabButton(pane, 0), w);
        w.MouseDown(p, MouseButton.Middle);
        w.MouseUp(p, MouseButton.Middle);
        await Ui.Settle();
        Assert.Single(w.Area.Panes);
        await Ui.Finish(w);
    }

    [AvaloniaFact]
    public async Task CopyToLightsUpPanesAndTabsToPickFrom()
    {
        string from = Folder("notes.txt", "more.txt"), right = Folder("r.txt"), third = Folder("t.txt"), behind = Folder("b.txt");
        var (w, _) = Open();
        w.Width = 1400;
        w.Height = 860;
        var pane = w.ActivePane;
        var other = w.Area.Ordered.Last();
        await Load(pane, from);
        await Load(other, behind);
        other.NewTab(Location.ThisPC, right);
        pane.NewTab(Location.ThisPC, third);
        await Ui.Settle();
        pane.SwitchTab(-1);
        await Ui.Until(() => pane.Rows.Any(r => r.Name == "notes.txt") && other.Rows.Any(r => r.Name == "r.txt"));
        w.PaneActivated(other);
        w.Split(other, Edge.Bottom);   // an empty pane: it can't take files
        w.PaneActivated(pane);
        pane.Select("notes.txt");

        var copy = pane.CopyToOtherPaneAsync(Shellpane.Core.Transfer.TransferMode.Copy, ask: true);
        await Ui.Until(() => w.Picker != null);
        await Ui.Settle(400);
        // The other pane first, then the tabs behind, wherever they are.
        Assert.Equal([right, third, behind], w.Picker!.Offered.Select(p => p.Tab.Path));
        w.MouseMove(Center(other, w));
        await Ui.Settle(100);
        Ui.Shot(w, "copy-to-picker");
        Assert.Equal(right, w.Picker.Highlighted?.Tab.Path);
        // A tab that's lit in its strip can be clicked right there.
        w.MouseMove(Center(TabButton(other, 0), w));
        Assert.Equal(behind, w.Picker.Highlighted?.Tab.Path);
        w.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        await copy;
        Assert.Null(w.Picker);
        Assert.Empty(Directory.GetFiles(behind, "notes.txt"));

        // By number.
        copy = pane.CopyToOtherPaneAsync(Shellpane.Core.Transfer.TransferMode.Copy, ask: true);
        await Ui.Until(() => w.Picker != null);
        await Ui.Settle();
        w.KeyPressQwerty(PhysicalKey.Digit2, RawInputModifiers.None);
        await copy;
        await Ui.Until(() => File.Exists(Path.Combine(third, "notes.txt")), what: "the copy to a tab behind");

        // By a click on the tab itself.
        copy = pane.CopyToOtherPaneAsync(Shellpane.Core.Transfer.TransferMode.Move, ask: true);
        await Ui.Until(() => w.Picker != null);
        await Ui.Settle();
        w.MouseDown(Center(TabButton(other, 0), w), MouseButton.Left);
        w.MouseUp(Center(TabButton(other, 0), w), MouseButton.Left);
        await copy;
        await Ui.Until(() => File.Exists(Path.Combine(behind, "notes.txt")) && !File.Exists(Path.Combine(from, "notes.txt")), what: "the move");
        await Ui.Finish(w);
    }

    [AvaloniaFact]
    public async Task OnePaneWithSeveralTabsCanCopyBetweenThem()
    {
        string a = Folder("a.txt"), b = Folder("b.txt");
        var (w, app) = Open();
        app.CommanderKeys = true;
        w.ClosePane(w.Area.Ordered.Last());
        var pane = w.ActivePane;
        await Load(pane, b);
        pane.NewTab(Location.ThisPC, a);
        await Ui.Until(() => pane.Rows.Any(r => r.Name == "a.txt"));
        pane.FocusList();
        pane.Select("a.txt");
        w.KeyPressQwerty(PhysicalKey.F5, RawInputModifiers.None);
        await Ui.Until(() => w.Picker != null);
        await Ui.Settle(300);
        Ui.Shot(w, "copy-to-own-tab");
        w.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);   // the only place there is
        await Ui.Until(() => File.Exists(Path.Combine(b, "a.txt")));
        await Ui.Finish(w);
    }

    [AvaloniaFact]
    public async Task TabsAndPanesCanBeMovedAbout()
    {
        string a = Folder("a.txt"), b = Folder("b.txt"), c = Folder("c.txt");
        var (w, _) = Open();
        var left = w.ActivePane;
        var right = w.Area.Ordered.Last();
        await Load(left, a);
        await Load(right, c);
        left.NewTab(Location.ThisPC, b);
        await Ui.Until(() => left.Rows.Any(r => r.Name == "b.txt"));
        await Ui.Settle();

        // Drag the first tab onto the bottom of the right pane: it becomes a pane there.
        var at = Center(TabButton(left, 0), w);
        w.MouseDown(at, MouseButton.Left);
        w.MouseMove(at + new Point(4, 0), RawInputModifiers.LeftMouseButton);
        w.MouseMove(at + new Point(20, 6), RawInputModifiers.LeftMouseButton);
        var target = right.TranslatePoint(new Point(right.Bounds.Width / 2, right.Bounds.Height * 0.85), w)!.Value;
        w.MouseMove(target, RawInputModifiers.LeftMouseButton);
        await Ui.Settle(100);
        Ui.Shot(w, "drag-tab");
        w.MouseUp(target, MouseButton.Left);
        await Ui.Settle();
        Assert.Equal(3, w.Area.Panes.Count);
        Assert.Equal([b], left.Tabs.Select(t => t.Path));
        var moved = w.Area.Ordered.Last();
        Assert.Equal(a, moved.CurrentPath);

        // Drop it in the middle of the left pane: it joins as a tab.
        w.Move(moved, null, new MoveTarget.Join(left));
        await Ui.Until(() => left.CurrentPath == a && left.TabCount == 2);
        Assert.Equal(2, w.Area.Panes.Count);

        // A whole pane goes to another side of the window.
        w.Move(right, null, new MoveTarget.Outer(Edge.Left));
        Assert.Equal([right, left], w.Area.Ordered);

        // Esc leaves everything where it was.
        await Ui.Settle();
        at = Center(TabButton(left, 0), w);
        w.MouseDown(at, MouseButton.Left);
        w.MouseMove(at + new Point(30, 30), RawInputModifiers.LeftMouseButton);
        w.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        w.MouseUp(at + new Point(30, 30), MouseButton.Left);
        await Ui.Settle();
        Assert.Equal(2, w.Area.Panes.Count);
        Assert.Equal(1, left.Opacity);
        await Ui.Finish(w);
    }

    [AvaloniaFact]
    public async Task NewPanesOfferPlacesToOpenAndTheLastPaneEmpties()
    {
        var root = Folder("a.txt");
        var app = AppServices.CreateInMemory();
        app.Favorites.Save(new Favorite { Name = "Production web", Host = "web1.example.com", Username = "deploy", Colour = "green" });
        app.Bookmarks.Add(Place.ThisPC, root, "My project");
        var (w, _) = Open(app);
        w.Split(w.ActivePane, Edge.Right);
        var fresh = w.ActivePane;
        Assert.True(fresh.IsStartPage);
        await Ui.Settle(300);
        Ui.Shot(w, "start-page");
        var tile = fresh.GetVisualDescendants().OfType<Button>().First(b => b.Tag as string == "My project");
        tile.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await Ui.Until(() => fresh.CurrentPath == root && fresh.Rows.Count == 1);
        Assert.Empty(fresh.CurrentTab.Back);

        while (w.Area.Panes.Count > 1) w.ClosePane(w.Area.Ordered.Last());
        w.ClosePane(w.ActivePane);
        Assert.True(w.ActivePane.IsStartPage);
        Assert.Single(w.Area.Panes);
        // The address bar works there too.
        await w.ActivePane.NavigateAsync(Location.ThisPC, root);
        Assert.False(w.ActivePane.IsStartPage);
        await Ui.Finish(w);
    }

    [AvaloniaFact]
    public async Task PanesComeBackAsTheyWere()
    {
        string a = Folder("a.txt"), b = Folder("b.txt"), gone = Folder("g.txt");
        var (w, app) = Open();
        var left = w.ActivePane;
        await Load(left, a);
        left.NewTab(Location.ThisPC, gone);
        await Load(w.Area.Ordered.Last(), b);
        w.Area.Ordered.Last().SetView(ViewMode.Icons);
        w.Area.Ordered.Last().ZoomBy(1);
        w.Split(w.Area.Ordered.Last(), Edge.Bottom);
        var layout = w.Area.Layout.ToString();
        w.Close();
        Directory.Delete(gone, true);

        var (again, _) = Open(app);
        var panes = again.Area.Ordered.ToList();
        Assert.Equal(3, panes.Count);
        Assert.Equal([a, gone], panes[0].Tabs.Select(t => t.Path).Take(2));
        Assert.Equal(ViewMode.Icons, panes[1].View);
        Assert.Equal(1.15, panes[1].ZoomFactor);
        Assert.True(panes[2].IsStartPage);
        Assert.Equal(panes[2], again.ActivePane);
        Assert.IsType<PaneLayout.Split>(again.Area.Layout);
        // A folder that has gone since is the home folder now, not an error.
        await Ui.Until(() => panes[0].CurrentPath == Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), what: "the home folder instead");
        await Ui.Finish(again);
    }

    [AvaloniaFact]
    public async Task FewerPanesKeepTheirFoldersAsTabs()
    {
        string a = Folder("a.txt"), b = Folder("b.txt");
        var (w, _) = Open();
        await Load(w.Area.Ordered.First(), a);
        await Load(w.Area.Ordered.Last(), b);
        w.ApplyPresetForTest(LayoutPreset.Grid);
        Assert.Equal(4, w.Area.Panes.Count);
        Assert.Equal(2, w.Area.Ordered.Count(p => p.IsStartPage));
        await w.Area.Ordered.Last().NavigateAsync(Location.ThisPC, a);
        w.ApplyPresetForTest(LayoutPreset.Stacked);
        Assert.Equal(2, w.Area.Panes.Count);
        Assert.Equal([b, a], w.Area.Ordered.Last().Tabs.Select(t => t.Path));
        await Ui.Finish(w);
    }

    [AvaloniaFact]
    public async Task FoldersOpenInPlaceInTheList()
    {
        var root = Folder("src/lib/deep.c", "src/main.c", "docs/read.me", "zed.txt");
        var (w, _) = Open();
        var pane = w.ActivePane;
        await Load(pane, root);
        pane.FocusList();
        pane.Select("src");
        w.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
        await Ui.Until(() => pane.Rows.Any(r => r.Name == "main.c"));
        Assert.Equal(["docs", "src", "lib", "main.c", "zed.txt"], pane.Rows.Select(r => r.Name));
        w.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);   // into it
        Assert.Equal("lib", pane.CurrentRow?.Name);
        w.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
        await Ui.Until(() => pane.Rows.Any(r => r.Name == "deep.c"));
        await Ui.Settle(200);
        Ui.Shot(w, "open-in-place");

        // Sorted the other way round, what's in a folder still follows it.
        pane.SortBy("Name", true);
        await Ui.Settle();
        Assert.Equal(["zed.txt", "src", "main.c", "lib", "deep.c", "docs"], pane.RowsInOrder().Select(r => r.Name));
        pane.SortBy("Name", false);
        await Ui.Settle();

        // Still open after a reload; closing the outer folder closes what's inside, and the selection lands on it.
        File.WriteAllText(Path.Combine(root, "src", "new.c"), "x");
        await pane.ReloadAsync();
        Assert.Contains(pane.Rows, r => r.Name == "new.c");
        pane.CloseInPlace(pane.Rows.First(r => r.Name == "src"));
        Assert.Equal(["docs", "src", "zed.txt"], pane.Rows.Select(r => r.Name));
        Assert.Equal("src", pane.CurrentRow?.Name);
        await Ui.Finish(w);
    }

    [AvaloniaFact]
    public async Task IconViewSelectsOpensAndRenames()
    {
        var root = Folder(Enumerable.Range(1, 30).Select(i => $"file {i}.txt").Append("sub/inner.txt").ToArray());
        var (w, _) = Open();
        var pane = w.ActivePane;
        await Load(pane, root);
        pane.FocusList();
        w.KeyPressQwerty(PhysicalKey.Digit2, RawInputModifiers.Control);
        await Ui.Settle(500);
        Assert.Equal(ViewMode.Icons, pane.View);
        var icons = pane.IconsView!;
        Assert.Equal(31, icons.Items.Count);
        w.KeyPressQwerty(PhysicalKey.Home, RawInputModifiers.None);
        w.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
        Assert.Equal("file 1.txt", pane.CurrentRow?.Name);
        w.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.Shift);
        Assert.Equal(2, pane.Targets().Count);
        Ui.Shot(w, "icon-view");

        // Click one, and drag a box over several.
        var first = icons.TranslatePoint(new Point(60, 60), w)!.Value;
        w.MouseDown(first, MouseButton.Left);
        w.MouseUp(first, MouseButton.Left);
        Assert.Equal(["sub"], pane.Targets().Select(t => t.Name));

        pane.Select("file 3.txt");
        w.KeyPressQwerty(PhysicalKey.F2, RawInputModifiers.None);
        await Ui.Until(() => icons.GetVisualDescendants().OfType<TextBox>().Any(t => t.IsFocused));
        icons.GetVisualDescendants().OfType<TextBox>().First().Text = "renamed.txt";
        w.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        await Ui.Until(() => File.Exists(Path.Combine(root, "renamed.txt")));
        await Ui.Until(() => pane.CurrentRow?.Name == "renamed.txt");

        pane.Select("sub");
        w.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        await Ui.Until(() => pane.CurrentPath.EndsWith("sub") && pane.Rows.Count == 1);
        await Ui.Finish(w);
    }

    [AvaloniaFact]
    public async Task ColumnViewFollowsTheDeepestFolder()
    {
        var root = Folder("src/lib/deep.c", "src/main.c", "docs/read.me");
        var (w, _) = Open();
        var pane = w.ActivePane;
        await Load(pane, root);
        pane.SetView(ViewMode.Columns);
        var columns = pane.Columns!;
        await Ui.Until(() => columns.GetVisualDescendants().OfType<ListBoxItem>().Any());
        columns.Select("src");
        await Ui.Until(() => pane.CurrentPath == Path.Combine(root, "src") && columns.Count == 2);
        await Ui.Settle(200);
        Assert.Equal(["src"], pane.Targets().Select(t => t.Name));   // a command acts on the folder picked, as in Finder
        columns.Select("lib");
        await Ui.Until(() => columns.Count == 3);
        await Ui.Settle(300);
        Ui.Shot(w, "column-view");
        Assert.Equal([root, Path.Combine(root, "src"), Path.Combine(root, "src", "lib")], columns.Folders);
        // Going somewhere else starts the columns again from there.
        await pane.NavigateAsync(Location.ThisPC, Path.Combine(root, "docs"));
        await Ui.Until(() => columns.Count == 1);
        pane.SetView(ViewMode.List);
        Assert.Contains(pane.Rows, r => r.Name == "read.me");
        await Ui.Finish(w);
    }

    [AvaloniaFact]
    public async Task ZoomIsPerPaneAndNewPanesStartAtTheLastOne()
    {
        var root = Folder("a.txt");
        var (w, _) = Open();
        var pane = w.ActivePane;
        await Load(pane, root);
        w.KeyPressQwerty(PhysicalKey.Equal, RawInputModifiers.Control);
        w.KeyPressQwerty(PhysicalKey.Equal, RawInputModifiers.Control);
        Assert.Equal(1.3, pane.ZoomFactor);
        Assert.Equal(1, w.Area.Ordered.Last().ZoomFactor);
        w.Split(pane, Edge.Bottom);
        Assert.Equal(1.3, w.ActivePane.ZoomFactor);
        w.PaneActivated(pane);
        w.KeyPressQwerty(PhysicalKey.Digit0, RawInputModifiers.Control);
        Assert.Equal(1, pane.ZoomFactor);
        await Ui.Finish(w);
    }

    [AvaloniaFact]
    public async Task ATypedPathThatIsntThereStaysToBeCorrected()
    {
        var root = Folder("a.txt", "sub/b.txt");
        var (w, _) = Open();
        var pane = w.ActivePane;
        await Load(pane, root);
        pane.FocusList();
        w.KeyPressQwerty(PhysicalKey.L, RawInputModifiers.Control);
        var box = pane.GetVisualDescendants().OfType<TextBox>().First(t => t.IsFocused);
        box.Text = Path.Combine(root, "nothing");
        w.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        await Ui.Until(() => pane.StatusText.StartsWith("There's no"));
        Assert.Equal(root, pane.CurrentPath);
        Assert.True(box.IsVisible);
        box.Text = Path.Combine(root, "sub", "b.txt");   // a file: its folder, with it selected
        w.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        await Ui.Until(() => pane.CurrentPath == Path.Combine(root, "sub") && pane.CurrentRow?.Name == "b.txt");
        await Ui.Finish(w);
    }
}
