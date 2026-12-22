using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Shellpane.App.Services;
using Shellpane.App.Theme;
using Shellpane.Core.Sftp;

namespace Shellpane.App.Views;

/// <summary>
/// Column view (Ctrl+3): a column for each folder, from the one the view started in to the deepest one opened. Picking a
/// folder shows what's in it in the next column, and the pane's address follows. Each column fills in when its listing arrives.
/// </summary>
sealed class ColumnsView : UserControl
{
    sealed class Column
    {
        public required string Folder { get; init; }
        public required ListBox List { get; init; }
        public required TextBlock Note { get; init; }
        public required Grid Root { get; init; }
    }

    readonly PaneView _pane;
    readonly StackPanel _stack = new() { Orientation = Orientation.Horizontal };
    readonly ScrollViewer _scroll;
    readonly List<Column> _columns = [];
    Location _location = Location.ThisPC;
    bool _following, _filling;

    public ColumnsView(PaneView pane)
    {
        _pane = pane;
        _scroll = new ScrollViewer { Content = _stack, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        Content = _scroll;
        PaneMoved();
    }

    public int Count => _columns.Count;
    public IReadOnlyList<string> Folders => _columns.Select(c => c.Folder).ToList();

    /// <summary>The selection a command acts on: what was picked last, in the deepest column that has a selection.</summary>
    public List<FileRow> Selected => _columns.LastOrDefault(c => c.List.SelectedItems?.Count > 0)?.List.SelectedItems!.OfType<FileRow>().ToList() ?? [];

    /// <summary>The pane went somewhere by itself (the address bar, Back, a favorite): the columns start again from there.</summary>
    public void PaneMoved()
    {
        if (_following) return;
        if (_location == _pane.Location && _columns.Count > 0 && _columns[^1].Folder == _pane.CurrentPath) return;
        _location = _pane.Location;
        CloseFrom(0);
        if (!_pane.IsStartPage) Open(_pane.CurrentPath);
    }

    /// <summary>Something changed on disk: every column is read again, keeping what's selected.</summary>
    public void Refresh()
    {
        foreach (var c in _columns.ToList()) _ = FillAsync(c);
    }

    void CloseFrom(int index)
    {
        while (_columns.Count > index)
        {
            _stack.Children.Remove(_columns[^1].Root);
            _columns.RemoveAt(_columns.Count - 1);
        }
    }

    Column Open(string folder)
    {
        var list = new ListBox
        {
            SelectionMode = SelectionMode.Multiple, Background = Brushes.Transparent, Tag = folder,
            ItemTemplate = new FuncDataTemplate<FileRow>((_, _) => new ColumnCell(), supportsRecycling: true),
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(list, Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled);
        var note = new TextBlock { FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(10, 24), TextWrapping = TextWrapping.Wrap, IsHitTestVisible = false };
        note.Res(TextBlock.ForegroundProperty, "SpTextMuted");
        var root = new Grid { Width = 230 * _pane.ZoomFactor, ColumnDefinitions = new ColumnDefinitions("*,4") };
        root.Children.Add(list);
        root.Children.Add(note);
        // The divider on its right makes this column wider or narrower.
        var grip = new Border { Background = Brushes.Transparent, Cursor = new Cursor(StandardCursorType.SizeWestEast), Child = new Border { Width = 1, HorizontalAlignment = HorizontalAlignment.Right }.Res(Border.BackgroundProperty, "SpBorder") };
        Grid.SetColumn(grip, 1);
        root.Children.Add(grip);
        double? start = null;
        grip.PointerPressed += (_, e) => { start = root.Width - e.GetPosition(this).X; e.Pointer.Capture(grip); e.Handled = true; };
        grip.PointerMoved += (_, e) => { if (start is double s) root.Width = Math.Clamp(e.GetPosition(this).X + s, 120, 800); };
        grip.PointerReleased += (_, e) => { start = null; e.Pointer.Capture(null); };

        var column = new Column { Folder = folder, List = list, Note = note, Root = root };
        list.SelectionChanged += (_, _) => { if (!_filling) SelectionChanged(column); };
        list.DoubleTapped += (_, e) =>
        {
            if (list.SelectedItem is FileRow { IsDirectory: false, IsDrive: false } && e.Source is Visual v && v.FindAncestorOfType<ListBoxItem>(true) != null) _ = _pane.OpenSelectionAsync();
        };
        list.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (!_pane.HandleKey(e) && Arrow(column, e)) e.Handled = true;
        }, RoutingStrategies.Tunnel);
        list.AddHandler(TextInputEvent, (_, e) => _pane.TypeAhead(e, list.ItemsSource?.OfType<FileRow>().ToList() ?? [], r => { list.SelectedItem = r; list.ScrollIntoView(r); }), RoutingStrategies.Tunnel);
        list.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (e.Source is Visual v && v.FindAncestorOfType<ListBoxItem>(true) != null) _pane.WatchForDrag(e);
        }, RoutingStrategies.Tunnel);
        list.AddHandler(PointerMovedEvent, (_, e) => _pane.DragMoved(e), RoutingStrategies.Tunnel, handledEventsToo: true);
        list.AddHandler(PointerReleasedEvent, (_, _) => _pane.DragEnded(), RoutingStrategies.Tunnel, handledEventsToo: true);
        list.ContextRequested += (_, e) => _pane.ShowContextMenu(e, (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(true)?.DataContext as FileRow, list, r => list.SelectedItem = r);
        _columns.Add(column);
        _stack.Children.Add(root);
        _ = FillAsync(column);
        Dispatcher.UIThread.Post(() => _scroll.Offset = new Vector(double.MaxValue, 0), DispatcherPriority.Background);
        return column;
    }

    async Task FillAsync(Column c)
    {
        var ops = _location.Ops;
        try
        {
            var rows = await _pane.ColumnRowsAsync(_location, c.Folder);
            if (!_columns.Contains(c) || ops != _location.Ops) return;
            _filling = true;
            try
            {
                var keep = c.List.SelectedItems?.OfType<FileRow>().Select(r => r.Entry.Path).ToHashSet() ?? [];
                c.List.ItemsSource = rows;
                foreach (var r in rows.Where(r => keep.Contains(r.Entry.Path))) c.List.SelectedItems?.Add(r);
            }
            finally { _filling = false; }
            c.Note.Text = rows.Count == 0 ? "This folder is empty" : "";
        }
        catch (Exception e)
        {
            if (_columns.Contains(c)) { c.List.ItemsSource = null; c.Note.Text = e.Message; }
        }
    }

    void SelectionChanged(Column c)
    {
        var i = _columns.IndexOf(c);
        if (i < 0) return;
        CloseFrom(i + 1);
        var picked = c.List.SelectedItems?.OfType<FileRow>().ToList() ?? [];
        var folder = c.Folder;
        if (picked is [{ } only] && (only.IsDirectory || only.IsDrive))
        {
            folder = only.Entry.Path;
            Open(folder);
        }
        _following = true;
        try { _pane.FollowColumns(folder); } finally { _following = false; }
    }

    bool Arrow(Column c, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None) return false;
        var i = _columns.IndexOf(c);
        if (e.Key == Key.Left && i > 0)
        {
            c.List.SelectedItems?.Clear();
            FocusRow(_columns[i - 1]);
            return true;
        }
        if (e.Key == Key.Right && i + 1 < _columns.Count)
        {
            var next = _columns[i + 1];
            if (next.List.SelectedItem == null && next.List.ItemCount > 0) next.List.SelectedIndex = 0;
            FocusRow(next);
            return true;
        }
        return false;
    }

    static void FocusRow(Column c)
    {
        if (c.List.SelectedIndex >= 0 && c.List.ContainerFromIndex(c.List.SelectedIndex) is { } item) item.Focus();
        else c.List.Focus();
    }

    public void FocusColumn()
    {
        if (_columns.LastOrDefault(c => c.List.SelectedItems?.Count > 0) is { } picked) FocusRow(picked);
        else if (_columns.Count > 0) FocusRow(_columns[^1]);
        else Focus();
    }

    public FileRow? Step(int by)
    {
        if (_columns.LastOrDefault(c => c.List.SelectedItems?.Count > 0) is not { } column) return null;
        var to = column.List.SelectedIndex + by;
        if (to < 0 || to >= column.List.ItemCount) return null;
        column.List.SelectedIndex = to;
        return column.List.SelectedItem as FileRow;
    }

    /// <summary>Selects an item by name in the deepest column that has it.</summary>
    public void Select(string name)
    {
        foreach (var c in Enumerable.Reverse(_columns))
        {
            if (c.List.ItemsSource?.OfType<FileRow>().FirstOrDefault(r => r.Name == name) is not { } row) continue;
            c.List.SelectedItem = row;
            c.List.ScrollIntoView(row);
            return;
        }
    }

    public string? FolderAt(object? source)
    {
        var item = (source as Visual)?.FindAncestorOfType<ListBoxItem>(true)?.DataContext as FileRow;
        if (item is { IsDirectory: true }) return item.Entry.Path;
        return (source as Visual)?.FindAncestorOfType<ListBox>(true)?.Tag as string;
    }
}

/// <summary>A row in a column: icon, name, and › on a folder.</summary>
sealed class ColumnCell : DockPanel
{
    readonly NameCell _name = new();
    readonly Control _more = Icons.Make(Icons.Chevron, 9, "SpTextMuted");

    public ColumnCell()
    {
        SetDock(_more, Dock.Right);
        Children.Add(_more);
        Children.Add(_name);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _more.IsVisible = DataContext is FileRow { IsDirectory: true } or FileRow { IsDrive: true };
    }
}
