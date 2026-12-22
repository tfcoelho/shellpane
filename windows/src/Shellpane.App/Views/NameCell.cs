using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Shellpane.App.Theme;

namespace Shellpane.App.Views;

/// <summary>
/// The Name column's cell: icon and name. The list reuses its cells for other rows while scrolling, so this sets its
/// parts directly from the row, which is much cheaper than a handful of bindings per cell.
/// </summary>
sealed class NameCell : StackPanel
{
    readonly Image _image = new() { Width = 16, Height = 16, Margin = new Thickness(6, 0, 6, 0), IsVisible = false };
    readonly TextBlock _text = new() { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    PathIcon? _vector;
    FileRow? _row;

    public NameCell()
    {
        Orientation = Orientation.Horizontal;
        RenderOptions.SetBitmapInterpolationMode(_image, BitmapInterpolationMode.HighQuality);
        Children.Add(_image);
        Children.Add(_text);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_row != null) _row.PropertyChanged -= OnRowChanged;
        _row = DataContext as FileRow;
        if (_row == null) return;
        _row.PropertyChanged += OnRowChanged;
        _text.Text = _row.Name;
        Opacity = _row.RowOpacity;
        ShowIcon(_row);
        ShowMark(_row);
    }

    void OnRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_row == null || sender != _row) return;
        if (e.PropertyName == nameof(FileRow.ShellIcon)) ShowIcon(_row);
        else if (e.PropertyName == nameof(FileRow.IsMarked)) ShowMark(_row);
    }

    /// <summary>Windows' own icon for the file, as in Explorer; the vector icon where Windows has none (or isn't there).</summary>
    void ShowIcon(FileRow row)
    {
        var shell = row.ShellIcon;
        _image.Source = shell;
        _image.IsVisible = shell != null;
        if (shell == null)
        {
            if (_vector == null) Children.Insert(1, _vector = new PathIcon { Width = 16, Height = 16, Margin = new Thickness(6, 0, 6, 0) });
            _vector.Data = row.IconGeometry;
            _vector.Res(PathIcon.ForegroundProperty, row.IconBrushKey);  // a theme resource: follows light and dark mode
        }
        if (_vector != null) _vector.IsVisible = shell == null;
    }

    void ShowMark(FileRow row)
    {
        if (row.IsMarked)
        {
            _text.FontWeight = FontWeight.Bold;
            _text.Res(TextBlock.ForegroundProperty, "SpMarked");
        }
        else
        {
            _text.ClearValue(TextBlock.FontWeightProperty);
            _text.ClearValue(TextBlock.ForegroundProperty);
        }
    }
}
