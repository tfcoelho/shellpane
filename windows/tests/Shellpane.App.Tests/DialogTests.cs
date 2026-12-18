using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Shellpane.App.Dialogs;
using Shellpane.App.Services;
using Shellpane.App.Views;
using Shellpane.Core.Storage;
using Shellpane.Core.Transfer;
using Xunit;

namespace Shellpane.App.Tests;

public class DialogTests
{
    static void Click(Button b) => b.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));

    static Button ButtonNamed(Control root, string text) =>
        root.GetVisualDescendants().OfType<Button>().First(b => b.Content as string == text);

    [AvaloniaFact]
    public async Task TheServerFormValidatesAndSaves()
    {
        var app = AppServices.CreateInMemory();
        var owner = new MainWindow(app);
        owner.Show();
        var form = new ServerForm(app, null);
        var shown = form.ShowAsync<object>(owner);
        await Ui.Settle();
        var boxes = form.GetVisualDescendants().OfType<TextBox>().ToList();
        Click(ButtonNamed(form, "Save"));
        await Ui.Settle();
        Assert.Contains(form.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Give the server a name.");
        Assert.True(form.IsVisible);
        boxes[0].Text = "Web";                       // name
        form.GetVisualDescendants().OfType<AutoCompleteBox>().First().Text = "web.example.com";
        boxes.First(b => b.Watermark == "22").Text = "70000";
        Click(ButtonNamed(form, "Save"));
        await Ui.Settle();
        Assert.Contains(form.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "The port must be a number from 1 to 65535.");
        boxes.First(b => b.Watermark == "22").Text = "2222";
        Click(ButtonNamed(form, "Save"));
        await shown;
        var saved = Assert.Single(app.Favorites.All());
        Assert.Equal("web.example.com", saved.Host);
        Assert.Equal(2222, saved.Port);
        Assert.NotNull(saved.KeychainRef);
        await Ui.Finish(owner);
    }

    [AvaloniaFact]
    public async Task TheSyncWindowComparesAndRuns()
    {
        var left = Ui.TempDir();
        var right = Ui.TempDir();
        File.WriteAllText(Path.Combine(left, "new.txt"), "n");
        Directory.CreateDirectory(Path.Combine(left, "img"));
        File.WriteAllText(Path.Combine(left, "img", "a.png"), "png");
        File.WriteAllText(Path.Combine(left, "same.txt"), "s");
        File.WriteAllText(Path.Combine(right, "same.txt"), "s");
        File.SetLastWriteTimeUtc(Path.Combine(right, "same.txt"), File.GetLastWriteTimeUtc(Path.Combine(left, "same.txt")));
        var app = AppServices.CreateInMemory();
        var owner = new MainWindow(app);
        owner.Show();
        var w = new SyncWindow(app, Location.ThisPC, left, Location.ThisPC, right, null);
        w.Show(owner);
        Click(ButtonNamed(w, "Compare"));
        var grid = w.GetVisualDescendants().OfType<DataGrid>().First();
        await Ui.Until(() => grid.ItemsSource is System.Collections.ICollection { Count: 3 }, what: "the comparison");
        await Ui.Settle(200);
        Ui.Shot(w, "sync-window");
        Click(ButtonNamed(w, "Sync"));
        await Ui.Until(() => File.Exists(Path.Combine(right, "img", "a.png")) && File.Exists(Path.Combine(right, "new.txt")), what: "the sync");
        await Ui.Finish(w);
        await Ui.Finish(owner);
    }

    [AvaloniaFact]
    public async Task TheConflictQuestionOffersEveryChoice()
    {
        var app = AppServices.CreateInMemory();
        var owner = new MainWindow(app);
        owner.Show();
        DialogWindow? shown = null;
        Action<DialogWindow> grab = d => shown = d;
        Dialogs.Dialogs.Showing += grab;
        var now = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var ask = ConflictDialog.AskAsync(new Conflict("report.pdf", "/srv/docs",
            new Shellpane.Core.Sftp.FileAttributes { Size = 120_000, ModificationTime = now - 86_400 },
            new Shellpane.Core.Sftp.FileAttributes { Size = 180_000, ModificationTime = now }, 4), LocalOps.Shared);
        await Ui.Until(() => shown != null);
        Dialogs.Dialogs.Showing -= grab;
        await Ui.Settle(200);
        Ui.Shot(shown!, "conflict");
        var texts = shown!.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
        Assert.Contains("Replace the file in the destination", texts);
        Assert.Contains("Skip this file", texts);
        Assert.Contains("Replace only if newer", texts);
        Assert.Contains("Do this for the next 4 conflicts", shown.GetVisualDescendants().OfType<CheckBox>().Select(c => c.Content as string));
        shown.GetVisualDescendants().OfType<CheckBox>().First().IsChecked = true;
        Click(shown.GetVisualDescendants().OfType<Button>().First(b => b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Keep both files")));
        var decision = await ask;
        Assert.Equal(new ConflictDecision(ConflictChoice.KeepBoth, true), decision);
        await Ui.Finish(owner);
    }
}
