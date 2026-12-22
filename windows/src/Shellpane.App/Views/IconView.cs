using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Shellpane.App.Services;
using Shellpane.App.Theme;

namespace Shellpane.App.Views;

/// <summary>
/// Icon view (Ctrl+2): a grid of big icons, with thumbnails for pictures on this PC. It draws only what's on screen, so a
/// folder of thousands of files scrolls as easily as a small one. The selection is the list's own: switching views keeps it.
/// </summary>
sealed class IconView : Control
{
    const double CellWidth = 112, CellHeight = 108, Gap = 6, Edge = 8, IconSize = 64;

    readonly PaneView _pane;
    readonly ScrollViewer _scroll;
    List<FileRow> _items = [];
    int _anchor = -1;
    Point? _band;
    Point _bandEnd;
    HashSet<FileRow> _bandKeeps = [];
    FileRow? _pressedSelected;
    TextBox? _renaming;

    public IconView(PaneView pane, ScrollViewer scroll)
    {
        _pane = pane;
        _scroll = scroll;
        Focusable = true;
        ClipToBounds = true;
        scroll.ScrollChanged += (_, _) => InvalidateVisual();
    }

    double Z => Zoom.GetFactor(this);
    double StepX => (CellWidth + Gap) * Z;
    double StepY => (CellHeight + Gap) * Z;
    int Columns => Math.Max(1, (int)((Math.Max(Bounds.Width, _scroll.Viewport.Width) - Edge * 2 + Gap * Z) / StepX));

    public IReadOnlyList<FileRow> Items => _items;

    public void RowsChanged()
    {
        _items = _pane.RowsInOrder();
        _anchor = -1;
        EndRename(false);
        InvalidateMeasure();
        InvalidateVisual();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == Zoom.FactorProperty) { InvalidateMeasure(); InvalidateVisual(); }
    }

    protected override Size MeasureOverride(Size available)
    {
        var width = double.IsInfinity(available.Width) ? _scroll.Viewport.Width : available.Width;
        var columns = Math.Max(1, (int)((width - Edge * 2 + Gap * Z) / StepX));
        _renaming?.Measure(new Size(CellWidth * Z, 40 * Z));
        return new Size(0, Edge * 2 + Math.Ceiling(_items.Count / (double)columns) * StepY);
    }

    protected override Size ArrangeOverride(Size final)
    {
        if (_renaming?.Tag is FileRow row && _items.IndexOf(row) is var i and >= 0)
        {
            var cell = CellAt(i, final.Width);
            _renaming.Arrange(new Rect(cell.X, cell.Y + (IconSize + 8) * Z, cell.Width, 30 * Z));
        }
        return final;
    }

    Rect CellAt(int index, double? width = null)
    {
        var columns = width is double w ? Math.Max(1, (int)((w - Edge * 2 + Gap * Z) / StepX)) : Columns;
        return new Rect(Edge + index % columns * StepX, Edge + index / columns * StepY, CellWidth * Z, CellHeight * Z);
    }

    public FileRow? HitTest(Point p)
    {
        var column = (int)((p.X - Edge) / StepX);
        var row = (int)((p.Y - Edge) / StepY);
        if (p.X < Edge || p.Y < Edge || column >= Columns) return null;
        var i = row * Columns + column;
        return i < _items.Count && CellAt(i).Contains(p) ? _items[i] : null;
    }

    public void Reveal(FileRow row)
    {
        var i = _items.IndexOf(row);
        if (i < 0 || _scroll.Viewport.Height <= 0) return;
        var cell = CellAt(i);
        var top = _scroll.Offset.Y;
        if (cell.Y < top) _scroll.Offset = new Vector(0, Math.Max(0, cell.Y - Edge));
        else if (cell.Bottom > top + _scroll.Viewport.Height) _scroll.Offset = new Vector(0, cell.Bottom + Edge - _scroll.Viewport.Height);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        context.DrawRectangle(Brushes.Transparent, null, new Rect(Bounds.Size));  // clicks between icons count too
        var top = _scroll.Offset.Y;
        var first = Math.Max(0, (int)((top - Edge) / StepY)) * Columns;
        var last = Math.Min(_items.Count, ((int)((top + _scroll.Viewport.Height) / StepY) + 1) * Columns);
        var selected = _pane.Grid.SelectedItems.OfType<FileRow>().ToHashSet();
        var face = new Typeface(Avalonia.Controls.Documents.TextElement.GetFontFamily(this));
        var text = Palette.Brush("SpText");
        for (var i = first; i < last; i++) Draw(context, _items[i], CellAt(i), selected.Contains(_items[i]), face, text);
        if (_band is Point from)
        {
            var accent = (Palette.Brush("SpAccent") as ISolidColorBrush)?.Color ?? Colors.Teal;
            context.DrawRectangle(new SolidColorBrush(accent, 0.15), new Pen(new SolidColorBrush(accent)), Between(from, _bandEnd));
        }
    }

    static Rect Between(Point a, Point b) => new(new Point(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y)), new Point(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y)));

    void Draw(DrawingContext context, FileRow row, Rect cell, bool selected, Typeface face, IBrush text)
    {
        using var faded = context.PushOpacity(row.RowOpacity);
        if (selected)
        {
            var accent = (Palette.Brush(IsFocused ? "SpAccent" : "SpSelectionInactive") as ISolidColorBrush)?.Color ?? Colors.Teal;
            context.DrawRectangle(new SolidColorBrush(accent, IsFocused ? 0.22 : 0.6), null, new RoundedRect(cell, 8));
        }
        var size = IconSize * Z;
        var box = new Rect(cell.X + (cell.Width - size) / 2, cell.Y + 6 * Z, size, size);
        var large = ShellIcons.LargeFor(row.Entry.Path, row.Name, row.IsDirectory || row.IsDrive, row.IsRemote, row.ModifiedSort, InvalidateVisual);
        var image = large ?? row.ShellIcon;
        if (image != null)
        {
            var fit = Math.Min(size / image.Size.Width, size / image.Size.Height);
            var w = image.Size.Width * fit;
            var h = image.Size.Height * fit;
            using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = Avalonia.Media.Imaging.BitmapInterpolationMode.HighQuality }))
                context.DrawImage(image, new Rect(image.Size), new Rect(box.X + (size - w) / 2, box.Y + (size - h) / 2, w, h));
        }
        else
        {
            var geometry = row.IconGeometry;
            using (context.PushTransform(Matrix.CreateScale(size / 24, size / 24) * Matrix.CreateTranslation(box.X, box.Y)))
                context.DrawGeometry(Palette.Brush(row.IconBrushKey), null, geometry);
        }
        if (_renaming?.Tag == row) return;
        var name = new FormattedText(row.Name, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, row.IsMarked ? new Typeface(face.FontFamily, weight: FontWeight.Bold) : face,
                                     12 * Z, row.IsMarked ? Palette.Brush("SpMarked") : text)
        {
            MaxTextWidth = cell.Width - 8, MaxLineCount = 2, TextAlignment = TextAlignment.Center, Trimming = TextTrimming.CharacterEllipsis,
        };
        context.DrawText(name, new Point(cell.X + 4, box.Bottom + 4 * Z));
    }

    // Mouse

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (e.Source is TextBox) return;
        EndRename(true);
        Focus();
        var at = e.GetPosition(this);
        var props = e.GetCurrentPoint(this).Properties;
        var hit = HitTest(at);
        var picked = _pane.Grid.SelectedItems;
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        _pressedSelected = null;
        if (props.IsRightButtonPressed)
        {
            if (hit == null) picked.Clear();
            else if (!picked.Contains(hit)) Pick(hit);
            return;
        }
        if (!props.IsLeftButtonPressed) return;
        if (hit == null)
        {
            if (!ctrl) picked.Clear();
            _bandKeeps = picked.OfType<FileRow>().ToHashSet();
            _band = _bandEnd = at;
            e.Pointer.Capture(this);
            return;
        }
        var i = _items.IndexOf(hit);
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) Range(i, ctrl);
        else if (ctrl)
        {
            if (picked.Contains(hit)) picked.Remove(hit); else picked.Add(hit);
            _anchor = i;
        }
        else if (picked.Contains(hit)) { _pressedSelected = hit; _anchor = i; }  // it may be the start of a drag of all of them
        else Pick(hit);
        _pane.WatchForDrag(e);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_band is not Point from) { _pane.DragMoved(e); return; }
        _bandEnd = e.GetPosition(this);
        var area = Between(from, _bandEnd);
        var columns = Columns;
        var wanted = new HashSet<FileRow>(_bandKeeps);
        var firstRow = Math.Max(0, (int)((area.Y - Edge) / StepY));
        for (var i = firstRow * columns; i < _items.Count; i++)
        {
            var cell = CellAt(i);
            if (cell.Y > area.Bottom) break;
            if (cell.Intersects(area)) wanted.Add(_items[i]);
        }
        var picked = _pane.Grid.SelectedItems;
        foreach (var gone in picked.OfType<FileRow>().Where(r => !wanted.Contains(r)).ToList()) picked.Remove(gone);
        foreach (var r in wanted) if (!picked.Contains(r)) picked.Add(r);
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_band != null) { _band = null; e.Pointer.Capture(null); InvalidateVisual(); }
        if (_pressedSelected != null && e.InitialPressMouseButton == MouseButton.Left && HitTest(e.GetPosition(this)) == _pressedSelected) Pick(_pressedSelected);
        _pressedSelected = null;
        _pane.DragEnded();
    }

    void Pick(FileRow row)
    {
        _pane.Grid.SelectedItem = row;
        if (_pane.Grid.SelectedItems.Count > 1)
        {
            _pane.Grid.SelectedItems.Clear();
            _pane.Grid.SelectedItem = row;
        }
        _anchor = _items.IndexOf(row);
        InvalidateVisual();
    }

    void Range(int to, bool add)
    {
        var from = _anchor < 0 ? 0 : _anchor;
        var picked = _pane.Grid.SelectedItems;
        if (!add) picked.Clear();
        for (var i = Math.Min(from, to); i <= Math.Max(from, to) && i < _items.Count; i++) if (!picked.Contains(_items[i])) picked.Add(_items[i]);
        _anchor = from;
        _cursor = to;
        InvalidateVisual();
    }

    int _cursor = -1;

    // Keyboard: the arrows move between icons; everything else is the pane's own keys.

    public bool Arrow(KeyEventArgs e)
    {
        if (_items.Count == 0 || e.KeyModifiers is not (KeyModifiers.None or KeyModifiers.Shift)) return false;
        var shift = e.KeyModifiers == KeyModifiers.Shift;
        var now = shift && _cursor >= 0 ? _cursor : _pane.CurrentRow is { } row ? _items.IndexOf(row) : -1;
        var page = Math.Max(1, (int)(_scroll.Viewport.Height / StepY)) * Columns;
        int? next = e.Key switch
        {
            Key.Left => now - 1, Key.Right => now + 1, Key.Up => now - Columns, Key.Down => now + Columns,
            Key.PageUp => Math.Max(0, now - page), Key.PageDown => Math.Min(_items.Count - 1, now + page),
            Key.Home when shift => 0, Key.End when shift => _items.Count - 1,
            _ => null,
        };
        if (next is not int to) return false;
        if (now < 0) to = 0;
        if (to < 0) return true;
        // Down from the row above a short last row goes to the last item.
        if (to >= _items.Count) to = e.Key == Key.Down && now / Columns < (_items.Count - 1) / Columns ? _items.Count - 1 : now;
        if (shift) { if (_anchor < 0) _anchor = Math.Max(now, 0); Range(to, false); } else { Pick(_items[to]); _cursor = to; }
        Reveal(_items[to]);
        return true;
    }

    protected override void OnGotFocus(GotFocusEventArgs e) { base.OnGotFocus(e); InvalidateVisual(); }
    protected override void OnLostFocus(Avalonia.Interactivity.RoutedEventArgs e) { base.OnLostFocus(e); InvalidateVisual(); }

    // Renaming under the icon

    public void BeginRename(FileRow row)
    {
        EndRename(false);
        Reveal(row);
        var box = new TextBox { Text = row.Name, Tag = row, FontSize = 12 * Z, Padding = new Thickness(4, 2), MinHeight = 24, TextAlignment = TextAlignment.Center };
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; EndRename(true); Focus(); }
            if (e.Key == Key.Escape) { e.Handled = true; EndRename(false); Focus(); }
        };
        box.LostFocus += (_, _) => EndRename(true);
        _renaming = box;
        LogicalChildren.Add(box);
        VisualChildren.Add(box);
        InvalidateMeasure();
        Dispatcher.UIThread.Post(() =>
        {
            box.Focus();
            var dot = row.IsDirectory ? -1 : row.Name.LastIndexOf('.');
            box.SelectionStart = 0;
            box.SelectionEnd = dot > 0 ? dot : row.Name.Length;
        });
    }

    void EndRename(bool keep)
    {
        if (_renaming is not { Tag: FileRow row } box) return;
        _renaming = null;
        VisualChildren.Remove(box);
        LogicalChildren.Remove(box);
        InvalidateVisual();
        if (keep) _pane.CommitRename(row, box.Text ?? "");
    }
}
