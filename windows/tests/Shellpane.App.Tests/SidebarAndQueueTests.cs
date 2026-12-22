using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Shellpane.App.Dialogs;
using Shellpane.App.Services;
using Shellpane.App.Views;
using Shellpane.Core.Storage;
using Shellpane.Core.Transfer;
using Xunit;

namespace Shellpane.App.Tests;

/// <summary>The sidebar's folding, editing and groups, the queue of copies, renaming, and the sync window's list.</summary>
public class SidebarAndQueueTests
{
    static string Folder(params string[] files)
    {
        var root = Ui.TempDir();
        foreach (var f in files)
        {
            var path = Path.Combine(root, f);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, f);
        }
        return root;
    }

    static void Click(Button b) => b.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
    static Button Named(Visual v, string text) => v.GetVisualDescendants().OfType<Button>().First(b => b.IsEffectivelyVisible && b.Content as string == text);
    static List<Shellpane.Core.Sftp.FileEntry> Entries(string folder) => LocalOps.Shared.ListAsync(folder).Result;

    [AvaloniaFact]
    public async Task SidebarSectionsAndGroupsFold()
    {
        var app = AppServices.CreateInMemory();
        var group = app.Groups.Create("Work");
        app.Favorites.Save(new Favorite { Name = "Web", Host = "web.example.com", GroupId = group.Id });
        var w = new MainWindow(app) { Width = 1200, Height = 900 };
        w.Show();
        bool Visible(string text) => w.GetVisualDescendants().OfType<Sidebar>().Single().GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == text && t.IsEffectivelyVisible);
        await Ui.Until(() => Visible("Web"), what: "the server in its group");
        await Ui.Settle(300);

        // The group's row folds it.
        TextBlock Text(string t) => w.GetVisualDescendants().OfType<Sidebar>().Single().GetVisualDescendants().OfType<TextBlock>().First(x => x.Text == t && x.IsEffectivelyVisible);
        Click(Text("Work").FindAncestorOfType<Button>()!);
        Assert.False(Visible("Web"));
        Assert.True(Visible("Work"));

        // A section's title folds the section; both stay folded after a redraw.
        var at = Text("Servers").TranslatePoint(new Point(4, 4), w)!.Value;
        w.MouseDown(at, MouseButton.Left);
        w.MouseUp(at, MouseButton.Left);
        Assert.False(Visible("Work"));
        app.NotifySavedItemsChanged();
        await Ui.Settle(300);
        Assert.False(Visible("Work"));
        Assert.True(Visible("Servers"));
        Ui.Shot(w, "sidebar-folded");
        await Ui.Finish(w);
    }

    [AvaloniaFact]
    public async Task FavoritesGroupsAndHostsHaveTheirOwnLook()
    {
        var app = AppServices.CreateInMemory();
        var folder = Folder("a.txt");
        app.Bookmarks.Add(Place.ThisPC, folder, "Data");
        var w = new MainWindow(app) { Width = 1200, Height = 900 };
        w.Show();
        var form = LookForm.For(app, app.Bookmarks.All().Single());
        var shown = form.ShowAsync<string>(w);
        await Ui.Settle();
        form.NameBox!.Text = "Experiments";
        form.Look.Choose("flask", "purple");
        await Ui.Settle();
        Ui.Shot(form, "look-form");
        Click(Named(form, "Save"));
        await shown;
        var b = app.Bookmarks.All().Single();
        Assert.Equal(("Experiments", "flask", "purple", folder), (b.Name, b.Icon, b.Colour, b.Path));

        var host = LookForm.ForHost(app, "sol");
        shown = host.ShowAsync<string>(w);
        await Ui.Settle();
        host.Look.Choose("cpu", "orange");
        Click(Named(host, "Save"));
        await shown;
        Assert.Equal(new Appearance("cpu", "orange"), app.Appearances.All()[AppearanceKey.Host("sol")]);

        // Saving that host as a server keeps its look.
        var server = new ServerForm(app, null, "sol");
        _ = server.ShowAsync<object>(w);
        await Ui.Settle();
        Ui.Shot(server, "server-form");
        Click(Named(server, "Save"));
        await Ui.Settle();
        var saved = app.Favorites.All().Single();
        Assert.Equal(("cpu", "orange"), (saved.Icon, saved.Colour));
        await Ui.Finish(w);
    }

    [AvaloniaFact]
    public async Task CopiesWaitTheirTurnAndCanGoSooner()
    {
        string from = Folder("one.txt", "two.txt", "three.txt"), to = Folder("one.txt"), other = Ui.TempDir();
        var app = AppServices.CreateInMemory();
        app.Transfers.MostAtOnce = 1;
        var w = new MainWindow(app) { Width = 1200, Height = 800 };
        w.Show();
        var entries = Entries(from);
        TransferItem Copy(string name, string into) => app.Transfers.Start(TransferMode.Copy, [entries.Single(e => e.Name == name)], Location.ThisPC, Location.ThisPC, into);
        DialogWindow? question = null;
        void Showing(DialogWindow d) => question = d;
        Dialogs.Dialogs.Showing += Showing;
        var first = Copy("one.txt", to);   // there already: it asks, and the others wait
        var second = Copy("two.txt", other);
        var third = Copy("three.txt", other);
        await Ui.Until(() => question != null, what: "the question");
        Dialogs.Dialogs.Showing -= Showing;
        Assert.True(first.IsRunning);
        Assert.True(second.IsWaiting && third.IsWaiting);
        Assert.False(second.CanGoSooner);
        Assert.True(third.CanGoSooner);
        await Ui.Settle();
        Ui.Shot(w, "transfer-queue");
        Click(Named(w, "Start Sooner"));
        Assert.Equal([first, third, second], app.Transfers.Items);

        // One that's waiting can be dropped; then the first is answered and the rest run.
        app.Transfers.Dismiss(second);
        question!.Close();
        await Ui.Until(() => File.Exists(Path.Combine(other, "three.txt")), what: "the one that waited");
        Assert.False(File.Exists(Path.Combine(other, "two.txt")));
        await Ui.Finish(w);
    }

    [AvaloniaFact]
    public async Task AFailedCopySaysWhyAndRetries()
    {
        if (!OperatingSystem.IsWindows()) return;  // only Windows refuses to move a file that's open
        string from = Folder("ok.txt", "locked.txt"), to = Ui.TempDir();
        var app = AppServices.CreateInMemory();
        var w = new MainWindow(app) { Width = 1200, Height = 800 };
        w.Show();
        TransferItem item;
        using (new FileStream(Path.Combine(from, "locked.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            item = app.Transfers.Start(TransferMode.Move, Entries(from), Location.ThisPC, Location.ThisPC, to);
            await Ui.Until(() => item.IsFinished, what: "the failure");
        }
        Assert.True(item.CanRetry);
        Assert.Contains("locked.txt: ", item.Problems);
        await Ui.Settle();
        Ui.Shot(w, "transfer-failed");
        Click(Named(w, "Retry"));
        await Ui.Until(() => File.Exists(Path.Combine(to, "locked.txt")), what: "the retry");
        await Ui.Until(() => app.Transfers.Items.Single().Progress.State == BatchState.Done, what: "it to finish well");
        Assert.Equal(2, Directory.GetFiles(to).Length);
        await Ui.Finish(w);
    }

    [AvaloniaFact]
    public async Task RenamingNeverReplacesAnotherFile()
    {
        var root = Folder("a.txt", "b.txt");
        var app = AppServices.CreateInMemory();
        var w = new MainWindow(app) { Width = 1200, Height = 800 };
        w.Show();
        var pane = w.ActivePane;
        await pane.NavigateAsync(Location.ThisPC, root);
        await Ui.Until(() => pane.Rows.Count == 2);
        DialogWindow? shown = null;
        void Showing(DialogWindow d) => shown = d;
        Dialogs.Dialogs.Showing += Showing;
        pane.CommitRename(pane.Rows.First(r => r.Name == "a.txt"), "b.txt");
        await Ui.Until(() => shown != null, what: "the refusal");
        Dialogs.Dialogs.Showing -= Showing;
        shown!.Close();
        Assert.Equal("a.txt", File.ReadAllText(Path.Combine(root, "a.txt")));
        Assert.Equal("b.txt", File.ReadAllText(Path.Combine(root, "b.txt")));

        // Changing only the case is a rename like any other.
        pane.CommitRename(pane.Rows.First(r => r.Name == "a.txt"), "A.txt");
        await Ui.Until(() => pane.Rows.Any(r => r.Name == "A.txt"), what: "the new case");
        await Ui.Finish(w);
    }

    [AvaloniaFact]
    public async Task TheSyncListCanBeFilteredAndGoesOutOfDate()
    {
        string left = Folder("new.txt", "same.txt"), right = Folder("same.txt");
        File.SetLastWriteTimeUtc(Path.Combine(right, "same.txt"), File.GetLastWriteTimeUtc(Path.Combine(left, "same.txt")));
        var app = AppServices.CreateInMemory();
        var w = new MainWindow(app) { Width = 1200, Height = 800 };
        w.Show();
        var pane = w.ActivePane;
        await pane.NavigateAsync(Location.ThisPC, right);
        w.PaneActivated(pane);
        var opened = false;
        var sync = new SyncWindow(app, Location.ThisPC, left, Location.ThisPC, right, null);
        sync.Synced += (_, _) => opened = true;
        sync.Show(w);
        await Ui.Settle(300);
        var grid = sync.GetVisualDescendants().OfType<DataGrid>().First();
        int Count() => ((System.Collections.ICollection)grid.ItemsSource!).Count;
        RadioButton Filter(string t) => sync.GetVisualDescendants().OfType<RadioButton>().First(r => (r.Content as string)?.StartsWith(t) == true);
        Click(Named(sync, "Compare"));
        await Ui.Until(() => Count() == 1, what: "the change");
        Filter("Unchanged").IsChecked = true;
        Assert.Equal(1, Count());
        Filter("All").IsChecked = true;
        Assert.Equal(2, Count());
        await Ui.Settle();
        Ui.Shot(sync, "sync-all");

        // Another option: the list no longer says what Sync would do.
        var hidden = sync.GetVisualDescendants().OfType<CheckBox>().First(c => c.Content as string == "Include hidden files");
        hidden.IsChecked = true;
        Assert.Equal(0, Count());
        Assert.False(Named(sync, "Sync").IsEnabled);

        Click(Named(sync, "Compare"));
        await Ui.Until(() => Count() == 1, what: "the change again");
        Click(Named(sync, "Sync"));
        await Ui.Until(() => opened && File.Exists(Path.Combine(right, "new.txt")), what: "the sync");
        await Ui.Until(() => sync.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text?.StartsWith("Already in sync") == true), what: "nothing left to do");
        await Ui.Settle();
        Ui.Shot(sync, "sync-done");
        await Ui.Finish(sync);
        await Ui.Finish(w);
    }
}
