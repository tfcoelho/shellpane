using Avalonia.Headless.XUnit;
using Shellpane.App.Services;
using Shellpane.App.Views;
using Xunit;

namespace Shellpane.App.Tests;

/// <summary>Shortcuts taken for speed that must not change what you see.</summary>
public class SpeedTests
{
    /// <summary>The order names had before it was made faster, kept as the reference.</summary>
    static int Reference(string a, string b)
    {
        int i = 0, j = 0;
        while (i < a.Length && j < b.Length)
        {
            if (char.IsDigit(a[i]) && char.IsDigit(b[j]))
            {
                var si = i; while (i < a.Length && char.IsDigit(a[i])) i++;
                var sj = j; while (j < b.Length && char.IsDigit(b[j])) j++;
                var na = a[si..i].TrimStart('0');
                var nb = b[sj..j].TrimStart('0');
                if (na.Length != nb.Length) return na.Length.CompareTo(nb.Length);
                var c = string.CompareOrdinal(na, nb);
                if (c != 0) return c;
                continue;
            }
            var x = string.Compare(a[i].ToString(), b[j].ToString(), StringComparison.CurrentCultureIgnoreCase);
            if (x != 0) return x;
            i++; j++;
        }
        var rest = (a.Length - i).CompareTo(b.Length - j);
        return rest != 0 ? rest : string.CompareOrdinal(a, b);
    }

    [Fact]
    public void NamesSortAsBefore()
    {
        const string letters = "aAbBzZéÉßıİ_-. 0019'(ñ中\u0301";
        var random = new Random(1);
        string Name() => new(Enumerable.Range(0, random.Next(0, 7)).Select(_ => letters[random.Next(letters.Length)]).ToArray());
        for (var n = 0; n < 50_000; n++)
        {
            var (a, b) = (Name(), Name());
            Assert.True(Math.Sign(Reference(a, b)) == Math.Sign(NaturalComparer.Instance.Compare(a, b)), $"“{a}” and “{b}”");
        }
    }

    [AvaloniaFact]
    public async Task ABigFolderIsListedInOrderAndKeepsItsSelection()
    {
        var root = Ui.TempDir();
        for (var i = 0; i < 1200; i++) File.WriteAllText(Path.Combine(root, $"file {i}.txt"), "");
        Directory.CreateDirectory(Path.Combine(root, "zebra"));
        var app = AppServices.CreateInMemory();
        var w = new MainWindow(app);
        w.Show();
        var pane = w.ActivePane;
        await pane.NavigateAsync(Location.ThisPC, root);
        Assert.Equal(["zebra", "file 0.txt", "file 1.txt", "file 2.txt"], pane.Rows.Take(4).Select(r => r.Name));
        Assert.Equal("file 1199.txt", pane.Rows[^1].Name);
        pane.Select("file 700.txt");
        File.Delete(Path.Combine(root, "file 3.txt"));
        await pane.ReloadAsync();
        Assert.Equal(1200, pane.Rows.Count);
        Assert.Equal(["file 700.txt"], pane.SelectedRows().Select(r => r.Name));
        await Ui.Finish(w);
    }

    [AvaloniaFact]
    public async Task AProgramsOwnIconArrivesWithoutHoldingUpTheList()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(Environment.SystemDirectory, "notepad.exe");
        var row = new FileRow(Shellpane.Core.Transfer.LocalOps.Entry(new FileInfo(path)));
        var changed = false;
        row.PropertyChanged += (_, e) => changed |= e.PropertyName == nameof(FileRow.ShellIcon);
        var first = row.ShellIcon;
        Assert.NotNull(first);  // the general program icon meanwhile
        await Ui.Until(() => changed, what: "notepad's own icon");
        Assert.NotSame(first, row.ShellIcon);
    }

    [AvaloniaFact]
    public async Task ProgressIsThinnedOutButTheLastOneIsShown()
    {
        var shown = new List<int>();
        var feed = new ProgressFeed<int>(shown.Add);
        await Task.Run(() => { for (var i = 1; i <= 100_000; i++) feed.Report(i); });
        await Ui.Until(() => shown.LastOrDefault() == 100_000, what: "the last progress");
        Assert.True(shown.Count < 100, $"{shown.Count} updates");
        feed.Report(5);
        feed.Stop();
        await Ui.Settle();
        Assert.Equal(100_000, shown[^1]);
    }
}
