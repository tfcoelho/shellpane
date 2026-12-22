using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Shellpane.App.Services;
using Shellpane.App.Theme;
using Shellpane.Core.Transfer;

namespace Shellpane.App.Dialogs;

/// <summary>File Explorer's "Replace or Skip Files" question: big choices to click, and "Do this for the next N conflicts".</summary>
public static class ConflictDialog
{
    public static async Task<ConflictDecision> AskAsync(Conflict c, IFileSystemOps destination)
    {
        var folderName = destination.LastComponent(c.DestinationFolder);
        var d = new DialogWindow("Replace or Skip Files", null, width: 520);
        d.AddContent(new TextBlock
        {
            Text = $"The destination “{folderName}” already has a {(c.Existing.FileType == Shellpane.Core.Sftp.FileType.Directory ? "folder" : "file")} named “{c.Name}”",
            TextWrapping = TextWrapping.Wrap, FontSize = 14,
        });
        var incomingNewer = (c.Incoming.ModificationTime ?? 0) > (c.Existing.ModificationTime ?? 0);
        string Describe(Shellpane.Core.Sftp.FileAttributes a) => $"{Format.Size(a.Size ?? 0)}, modified {Format.ExplorerDate(a.ModificationDate)}";
        Button Choice(string icon, string title, string detail, ConflictChoice choice)
        {
            var text = new StackPanel { Spacing = 2 };
            text.Children.Add(new TextBlock { Text = title, FontSize = 14, TextWrapping = TextWrapping.Wrap });
            if (detail.Length > 0) text.Children.Add(new TextBlock { Text = detail, FontSize = 12, TextWrapping = TextWrapping.Wrap }.Res(TextBlock.ForegroundProperty, "SpTextMuted"));
            var row = new DockPanel();
            var glyph = Icons.Make(icon, 18, "SpAccentText");
            glyph.Margin = new Thickness(0, 2, 12, 0);
            glyph.VerticalAlignment = VerticalAlignment.Top;
            DockPanel.SetDock(glyph, Dock.Left);
            row.Children.Add(glyph);
            row.Children.Add(text);
            var b = new Button
            {
                Content = row, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(12, 8), Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            };
            b.Click += (_, _) => d.Close(choice);
            return b;
        }
        d.AddContent(Choice(Icons.Copy, "Replace the file in the destination", "Copying in: " + Describe(c.Incoming) + (incomingNewer ? " (newer)" : ""), ConflictChoice.Replace));
        d.AddContent(Choice(Icons.Forward, "Skip this file", "Already there: " + Describe(c.Existing), ConflictChoice.Skip));
        d.AddContent(Choice(Icons.Plus, "Keep both files", "The one copied in gets a number added to its name", ConflictChoice.KeepBoth));
        if (c.Existing.ModificationTime != c.Incoming.ModificationTime)
            d.AddContent(Choice(Icons.Refresh, "Replace only if newer", incomingNewer ? "This one is newer" : "This one is older, so it would be skipped", ConflictChoice.ReplaceIfNewer));
        var all = new CheckBox { Content = $"Do this for the next {c.Remaining} conflicts", IsVisible = c.Remaining > 0 };
        d.AddContent(all);
        d.AddButton("Cancel", ConflictChoice.Stop, isCancel: true);
        var choice = await d.ShowAsync<object>();
        return new ConflictDecision(choice is ConflictChoice cc ? cc : ConflictChoice.Stop, all.IsChecked == true);
    }
}
