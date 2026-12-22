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
    /// <summary>▸ on a folder that can open in place: turned down when it's open.</summary>
    readonly Triangle _toggle = new() { Width = 16, Margin = new Thickness(2, 0, -4, 0), IsVisible = false };
    PathIcon? _vector;
    FileRow? _row;

    public NameCell()
    {
        Orientation = Orientation.Horizontal;
        RenderOptions.SetBitmapInterpolationMode(_image, BitmapInterpolationMode.HighQuality);
        _toggle.PointerPressed += (_, e) =>
        {
            if (_row is not { } row || !e.GetCurrentPoint(_toggle).Properties.IsLeftButtonPressed) return;
            e.Handled = true;
            Avalonia.VisualTree.VisualExtensions.FindAncestorOfType<PaneView>(this)?.ToggleInPlace(row);
        };
        Children.Add(_toggle);
        Children.Add(_image);
        Children.Add(_text);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == Zoom.FactorProperty) Resize();
    }

    void Resize()
    {
        var z = Zoom.GetFactor(this);
        _text.FontSize = 14 * z;
        _image.Width = _image.Height = 16 * z;
        if (_vector != null) _vector.Width = _vector.Height = 16 * z;
        if (_row != null) Margin = new Thickness(_row.Depth * 16 * z, 0, 0, 0);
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
        _toggle.IsVisible = _row.CanOpenInPlace;
        _toggle.IsOpen = _row.IsOpenInPlace;
        // Files line up with the folders beside them, whose ▸ takes room.
        _image.Margin = new Thickness(_row.CanOpenInPlace || _row.Parent == null && _row.Descending == null ? 6 : 20, 0, 6, 0);
        if (_vector != null) _vector.Margin = _image.Margin;
        Resize();
    }

    /// <summary>Drawn by hand: every row has one, and an icon control each would slow the list down.</summary>
    sealed class Triangle : Control
    {
        static readonly StreamGeometry Shut = StreamGeometry.Parse("M0,0 L4,4 L0,8"), Opened = StreamGeometry.Parse("M0,0 L4,4 L8,0");
        bool _open;

        public bool IsOpen
        {
            get => _open;
            set { if (_open != value) { _open = value; InvalidateVisual(); } }
        }

        public override void Render(DrawingContext context)
        {
            context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));  // all of it takes clicks
            var pen = new Pen(this.FindResource(ActualThemeVariant, "SpTextMuted") as IBrush ?? Brushes.Gray, 1.1);
            var (w, h) = _open ? (8, 4) : (4, 8);
            using (context.PushTransform(Matrix.CreateTranslation((Bounds.Width - w) / 2, (Bounds.Height - h) / 2)))
                context.DrawGeometry(null, pen, _open ? Opened : Shut);
        }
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
            if (_vector == null) Children.Insert(1, _vector = new PathIcon { Width = 16, Height = 16, Margin = _image.Margin });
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
