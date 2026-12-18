using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using Shellpane.App.Services;
using Shellpane.App.Theme;

namespace Shellpane.App.Views;

/// <summary>Running and recent copies along the bottom of the window, with pause and stop. Hidden when there are none.</summary>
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
        Child = new ScrollViewer { Content = list, MaxHeight = 160 };
        IsVisible = queue.Items.Count > 0;
        queue.Items.CollectionChanged += (_, _) => IsVisible = queue.Items.Count > 0;
    }

    static Control Row(TransferItem? item, TransferQueue queue)
    {
        if (item == null) return new Border();
        var title = new TextBlock { Text = $"{item.Title} {item.DestinationLabel}", FontWeight = FontWeight.SemiBold, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
        var status = new TextBlock { FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis };
        status.Bind(TextBlock.TextProperty, new Binding(nameof(TransferItem.Status)));
        status.Res(TextBlock.ForegroundProperty, "SpTextMuted");
        var bar = new ProgressBar { Minimum = 0, Maximum = 1, Height = 4, MinHeight = 4, Margin = new Thickness(0, 3) };
        bar.Bind(Avalonia.Controls.Primitives.RangeBase.ValueProperty, new Binding(nameof(TransferItem.Fraction)));
        bar.Bind(IsVisibleProperty, new Binding(nameof(TransferItem.IsFinished)) { Converter = Avalonia.Data.Converters.BoolConverters.Not });
        var pause = Icons.Button(Icons.Pause, "Pause or resume", item.TogglePause, 12);
        pause.Bind(IsVisibleProperty, new Binding(nameof(TransferItem.IsFinished)) { Converter = Avalonia.Data.Converters.BoolConverters.Not });
        var stop = Icons.Button(Icons.Close, "Stop, or dismiss when done", () => queue.Dismiss(item), 12);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        buttons.Children.Add(pause);
        buttons.Children.Add(stop);
        var text = new StackPanel();
        text.Children.Add(title);
        text.Children.Add(bar);
        text.Children.Add(status);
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
