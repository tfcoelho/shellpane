using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Layout;
using Avalonia.Media;
using Shellpane.App.Services;
using Shellpane.App.Theme;

namespace Shellpane.App.Views;

/// <summary>Running, waiting and failed copies along the bottom of the window, with pause, stop and retry. Hidden when there are none.</summary>
public sealed class TransfersPanel : Border
{
    public TransfersPanel(TransferQueue queue)
    {
        Padding = new Thickness(10, 6);
        BorderThickness = new Thickness(0, 1, 0, 0);
        this.Res(BorderBrushProperty, "SpBorder");
        this.Res(BackgroundProperty, "SpSurface");
        var list = new ItemsControl
        {
            ItemsSource = queue.Items,
            ItemTemplate = new FuncDataTemplate<TransferItem>((item, _) => Row(item, queue)),
        };
        var clear = Small("Clear Finished", queue.ClearFinished);
        clear.HorizontalAlignment = HorizontalAlignment.Right;
        clear.Margin = new Thickness(0, 2, 0, 0);
        var all = new DockPanel();
        DockPanel.SetDock(clear, Dock.Bottom);
        all.Children.Add(clear);
        all.Children.Add(new ScrollViewer { Content = list, MaxHeight = 190 });
        Child = all;
        void Refresh()
        {
            IsVisible = queue.Items.Count > 0;
            // With one, its own ✕ does it.
            clear.IsVisible = queue.Items.Count(i => i.IsFinished) > 1;
        }
        Refresh();
        queue.Changed += Refresh;
    }

    static Button Small(string text, Action click)
    {
        var b = new Button { Content = text, FontSize = 12, Padding = new Thickness(10, 2) };
        b.Click += (_, _) => click();
        return b;
    }

    static Control Row(TransferItem? item, TransferQueue queue)
    {
        if (item == null) return new Border();
        T Shown<T>(T c, string when, bool not = false) where T : Control
        {
            c.Bind(IsVisibleProperty, new Binding(when) { Converter = not ? BoolConverters.Not : null });
            return c;
        }
        var title = new TextBlock { Text = $"{item.Title} {item.DestinationLabel}", FontWeight = FontWeight.SemiBold, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
        var status = new TextBlock { FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis };
        status.Bind(TextBlock.TextProperty, new Binding(nameof(TransferItem.Status)));
        status.Res(TextBlock.ForegroundProperty, "SpTextMuted");
        var problems = Shown(new SelectableTextBlock { FontSize = 11, TextWrapping = TextWrapping.Wrap }, nameof(TransferItem.HasProblems));
        problems.Bind(TextBlock.TextProperty, new Binding(nameof(TransferItem.Problems)));
        problems.Res(TextBlock.ForegroundProperty, "SpDanger");
        var bar = Shown(new ProgressBar { Minimum = 0, Maximum = 1, Height = 4, MinHeight = 4, Margin = new Thickness(0, 3) }, nameof(TransferItem.IsRunning));
        bar.Bind(Avalonia.Controls.Primitives.RangeBase.ValueProperty, new Binding(nameof(TransferItem.Fraction)));
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
        buttons.Children.Add(Shown(Small("Start Sooner", () => queue.StartSooner(item)), nameof(TransferItem.CanGoSooner)));
        buttons.Children.Add(Shown(Small("Retry", () => queue.Retry(item)), nameof(TransferItem.CanRetry)));
        buttons.Children.Add(Shown(Icons.Button(Icons.Pause, "Pause or resume", item.TogglePause, 12), nameof(TransferItem.IsRunning)));
        buttons.Children.Add(Icons.Button(Icons.Close, "Stop, or dismiss when done", () => queue.Dismiss(item), 12));
        var text = new StackPanel();
        text.Children.Add(title);
        text.Children.Add(bar);
        text.Children.Add(status);
        text.Children.Add(problems);
        var row = new DockPanel { Margin = new Thickness(0, 3) };
        DockPanel.SetDock(buttons, Dock.Right);
        var icon = Icons.Make(Icons.Transfer, 16, "SpAccentText");
        icon.Margin = new Thickness(0, 0, 10, 0);
        DockPanel.SetDock(icon, Dock.Left);
        row.Children.Add(icon);
        row.Children.Add(buttons);
        row.Children.Add(text);
        return row;
    }
}
