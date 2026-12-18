using Avalonia.Headless.XUnit;
using Shellpane.App.Services;
using Shellpane.App.Views;
using Shellpane.Core;
using Shellpane.App.Services;
using Xunit;

namespace Shellpane.App.Tests;

/// <summary>Things that used to take the whole app down.</summary>
public class CrashTests
{
    [AvaloniaFact]
    public async Task ClosingToOnePaneThenSplittingAgainWorks()
    {
        var w = new MainWindow(AppServices.CreateInMemory());
        w.Show();
        w.ClosePane(w.Area.Ordered.Last());
        await Ui.Settle();
        Assert.Single(w.Area.Layout.PaneIds);
        w.Split(w.ActivePane, Edge.Right);
        await Ui.Settle();
        w.Split(w.ActivePane, Edge.Bottom);
        await Ui.Settle();
        Assert.Equal(3, w.Area.Layout.PaneIds.Count);
        foreach (var id in w.Area.Layout.PaneIds.Skip(1).ToList()) w.ClosePane(w.Area.Panes[id]);
        await Ui.Settle();
        w.Split(w.ActivePane, Edge.Left);
        await Ui.Settle();
        Assert.Equal(2, w.Area.Layout.PaneIds.Count);
        await Ui.Finish(w);
    }
}

/// <summary>Click everything, open every menu and layout, and fail on any error the safety net has to catch.</summary>
public class ExerciseEverythingTests
{
    static string Describe(Avalonia.Controls.Button b) =>
        (Avalonia.Controls.ToolTip.GetTip(b) as string) ??
        string.Join(" ", Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(b).OfType<Avalonia.Controls.TextBlock>().Select(t => t.Text));

    [AvaloniaFact]
    public async Task EveryButtonMenuAndLayoutRunsWithoutErrors()
    {
        var caught = new List<string>();
        Action<string, Exception> onError = (where, e) => caught.Add($"{where}: {e}");
        CrashGuard.Caught += onError;
        Action<Shellpane.App.Dialogs.DialogWindow> closeDialogs = d => Avalonia.Threading.Dispatcher.UIThread.Post(() => d.Close());
        Shellpane.App.Dialogs.Dialogs.Showing += closeDialogs;
        try
        {
            var root = Ui.TempDir();
            Directory.CreateDirectory(Path.Combine(root, "sub", "deeper"));
            File.WriteAllText(Path.Combine(root, "a.txt"), "a");
            File.WriteAllText(Path.Combine(root, "sub", "b.log"), "b");
            // A server that refuses at once (a closed local port), and no SSH config hosts: clicking them fails fast,
            // inside this test, instead of a connection attempt running on into the next test.
            var emptyConfig = Path.Combine(root, "ssh_config");
            File.WriteAllText(emptyConfig, "");
            Environment.SetEnvironmentVariable("SHELLPANE_SSH_CONFIG", emptyConfig);
            var app = AppServices.CreateInMemory();
            app.Favorites.Save(new Shellpane.Core.Storage.Favorite { Name = "Refuses", Host = "127.0.0.1", Port = 9 });
            app.Bookmarks.Add(Shellpane.Core.Storage.Place.ThisPC, root, "Root");
            var w = new MainWindow(app) { Width = 1200, Height = 760 };
            w.Show();
            await w.ActivePane.NavigateAsync(Location.ThisPC, root);
            await Ui.Settle(200);

            async Task Step()
            {
                await Ui.Settle(80);
                foreach (var owned in w.OwnedWindows.ToList()) owned.Close();
                foreach (var popup in Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(w).OfType<Avalonia.Controls.ContextMenu>().ToList()) popup.Close();
            }

            // Every layout, then back to one pane and out again.
            foreach (var preset in Enum.GetValues<LayoutPreset>())
            {
                w.ApplyPresetForTest(preset);
                await Step();
            }
            foreach (var p in w.Area.Ordered.Skip(1).ToList()) w.ClosePane(p);
            w.Split(w.ActivePane, Edge.Right);
            await Step();

            // Tabs.
            var pane = w.ActivePane;
            pane.NewTab(Location.ThisPC, Path.Combine(root, "sub"));
            pane.SwitchTab(1);
            pane.SwitchTab(-1);
            pane.CloseTab();
            await Step();

            // This PC, search, filter, rename, new folder, properties, sort.
            await pane.NavigateAsync(Location.ThisPC, Shellpane.Core.Transfer.LocalOps.Root);
            await Step();
            await pane.NavigateAsync(Location.ThisPC, root);
            await pane.RunSearchAsync("b");
            await Ui.Until(() => pane.Rows.Count > 0);
            pane.ExitSearch();
            pane.ShowFilterBox();
            pane.BeginRename();
            await pane.NewFolderAsync();
            await Step();
            foreach (var column in new[] { "Name", "Date modified", "Type", "Size" }) { pane.SortBy(column, true); pane.SortBy(column, false); }
            pane.EditPath();
            await Step();
            pane.FocusList();

            // Every button in the command bar and the sidebar (menus open and close, dialogs close themselves).
            var buttons = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(w).OfType<Avalonia.Controls.Button>()
                .Where(b => b.IsEffectivelyVisible && b.IsEffectivelyEnabled).ToList();
            foreach (var b in buttons)
            {
                if (b.Parent == null) continue;  // gone with an earlier rebuild
                try { b.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent)); }
                catch (Exception e) { caught.Add($"clicking {Describe(b)}: {e}"); }
                await Step();
            }
            // Again after the sidebar has been redrawn (it is, after connecting or when shares change).
            app.NotifySavedItemsChanged();
            await Ui.Settle(100);
            foreach (var b in Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(w).OfType<Avalonia.Controls.Button>()
                         .Where(b => b.IsEffectivelyVisible && b.IsEffectivelyEnabled && Avalonia.VisualTree.VisualExtensions.FindAncestorOfType<Sidebar>(b) != null).ToList())
            {
                if (b.Parent == null) continue;
                try { b.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent)); }
                catch (Exception e) { caught.Add($"clicking {Describe(b)} after a redraw: {e}"); }
                await Step();
            }
            await Ui.Settle(1500);  // let the refused connection report back (its message closes itself here)
            await Ui.Finish(w);
            Assert.True(caught.Count == 0, string.Join("\n\n", caught));
        }
        finally
        {
            CrashGuard.Caught -= onError;
            Shellpane.App.Dialogs.Dialogs.Showing -= closeDialogs;
        }
    }
}
