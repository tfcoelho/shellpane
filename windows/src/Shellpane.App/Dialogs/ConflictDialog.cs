using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Shellpane.App.Services;
using Shellpane.App.Theme;
using Shellpane.Core.Transfer;

namespace Shellpane.App.Dialogs;

/// <summary>“report.pdf” is already there: replace it, skip it, keep both, or stop. With "do this for the rest".</summary>
public static class ConflictDialog
{
    public static async Task<ConflictDecision> AskAsync(Conflict c, IFileSystemOps destination)
    {
        var folderName = destination.LastComponent(c.DestinationFolder);
        var d = new DialogWindow($"“{c.Name}” is already in “{folderName}”", null, width: 600);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), RowDefinitions = new RowDefinitions("Auto,Auto"), Margin = new Avalonia.Thickness(0, 4) };
        void Row(int r, string label, Shellpane.Core.Sftp.FileAttributes a, bool newer)
        {
            var l = new TextBlock { Text = label, FontWeight = FontWeight.SemiBold, Margin = new Avalonia.Thickness(0, 2, 12, 2) };
            var text = $"{Format.Size(a.Size ?? 0)}, modified {Format.Date(a.ModificationDate)}" + (newer ? " (newer)" : "");
            var v = new TextBlock { Text = text, Margin = new Avalonia.Thickness(0, 2) };
            Grid.SetRow(l, r); Grid.SetRow(v, r); Grid.SetColumn(v, 1);
            grid.Children.Add(l); grid.Children.Add(v);
        }
        var incomingNewer = (c.Incoming.ModificationTime ?? 0) > (c.Existing.ModificationTime ?? 0);
        Row(0, "Already there:", c.Existing, !incomingNewer && c.Existing.ModificationTime != c.Incoming.ModificationTime);
        Row(1, "Copying in:", c.Incoming, incomingNewer);
        d.AddContent(grid);
        var all = new CheckBox { Content = c.Remaining > 0 ? $"Do this for the rest ({c.Remaining} more to check)" : "Do this for the rest", IsVisible = c.Remaining > 0 };
        d.AddContent(all);
        d.AddButton("Stop", ConflictChoice.Stop, isCancel: true);
        d.AddButton("Skip", ConflictChoice.Skip);
        d.AddButton("Keep Both", ConflictChoice.KeepBoth);
        if (incomingNewer || c.Existing.ModificationTime != c.Incoming.ModificationTime) d.AddButton("Replace if Newer", ConflictChoice.ReplaceIfNewer);
        d.AddButton("Replace", ConflictChoice.Replace, isDefault: true);
        var choice = await d.ShowAsync<object>();
        return new ConflictDecision(choice is ConflictChoice cc ? cc : ConflictChoice.Stop, all.IsChecked == true);
    }
}
