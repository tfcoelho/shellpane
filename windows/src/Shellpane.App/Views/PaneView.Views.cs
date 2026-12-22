using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.VisualTree;
using Shellpane.App.Services;
using Shellpane.Core.Sftp;

namespace Shellpane.App.Views;

/// <summary>How a pane shows its folder: a detailed list, big icons, or a column for each folder.</summary>
public enum ViewMode { List, Icons, Columns }

/// <summary>
/// The list, icon and column views, and the pane's size. The list is always there underneath and holds the rows and the
/// selection; icon view draws from it, so switching keeps what's selected.
/// </summary>
public sealed partial class PaneView
{
    ViewMode _viewMode;
    double _zoom = 1;
    IconView? _icons;
    ScrollViewer? _iconScroll;
    ColumnsView? _columns;
    readonly Grid _viewHost = new() { IsVisible = false };

    public ViewMode View => _viewMode;
    public double ZoomFactor => _zoom;
    internal IconView? IconsView => _icons;
    internal ColumnsView? Columns => _columns;

    public void SetView(ViewMode mode)
    {
        if (mode == _viewMode) return;
        var selected = SelectedRows().Select(r => r.Name).FirstOrDefault();
        _viewMode = mode;
        ApplyViewMode();
        if (selected != null && mode == ViewMode.Columns) Tab.SelectedName = selected;
        Fill(SelectedRows().Select(r => r.Entry.Path).ToHashSet());
        FocusView();
        _host.PaneChanged(this);
    }

    void ApplyViewMode()
    {
        var mode = _search != null && _viewMode == ViewMode.Columns ? ViewMode.List : _viewMode;  // results come from many folders: a list
        if (mode == ViewMode.Icons && _icons == null)
        {
            _iconScroll = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            _icons = new IconView(this, _iconScroll);
            _iconScroll.Content = _icons;
            _icons.AddHandler(KeyDownEvent, (_, e) =>
            {
                if (e.Source is TextBox) return;
                if (!HandleKey(e) && _icons.Arrow(e)) e.Handled = true;
            }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
            _icons.AddHandler(TextInputEvent, OnGridTextInput, Avalonia.Interactivity.RoutingStrategies.Tunnel);
            _icons.DoubleTapped += (_, e) => { if (_icons.HitTest(e.GetPosition(_icons)) != null) _ = OpenSelectionAsync(); };
            _icons.ContextRequested += (_, e) => ShowContextMenu(e, e.TryGetPosition(_icons, out var p) ? _icons.HitTest(p) : CurrentRow, _icons, r => _grid.SelectedItem = r);
            _viewHost.Children.Add(_iconScroll);
        }
        if (mode == ViewMode.Columns && _columns == null) _viewHost.Children.Add(_columns = new ColumnsView(this));
        if (_viewMode != ViewMode.Columns && _columns != null) { _viewHost.Children.Remove(_columns); _columns = null; }
        if (_iconScroll != null) _iconScroll.IsVisible = mode == ViewMode.Icons;
        if (_columns != null) _columns.IsVisible = mode == ViewMode.Columns;
        _viewHost.IsVisible = mode != ViewMode.List;
        // Out of sight rather than gone: it keeps the rows' order and the selection for the other views.
        _grid.Opacity = mode == ViewMode.List ? 1 : 0;
        _grid.IsHitTestVisible = _grid.Focusable = mode == ViewMode.List;
        if (mode == ViewMode.Icons) _icons!.RowsChanged();
    }

    /// <summary>The keyboard goes to whichever view is showing.</summary>
    void FocusView()
    {
        if (_viewMode == ViewMode.Icons)
        {
            // Just switched to: it can take the keyboard once it's in the window.
            if (!_icons!.Focus()) Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (_viewMode == ViewMode.Icons) _icons.Focus(); }, Avalonia.Threading.DispatcherPriority.Loaded);
        }
        else if (_columns is { IsVisible: true }) _columns.FocusColumn();
        else _grid.Focus();
    }

    void Reveal(FileRow row)
    {
        _grid.ScrollIntoView(row, null);
        if (_viewMode == ViewMode.Icons) _icons?.Reveal(row);
    }

    internal List<FileRow> RowsInOrder() => ViewRows();

    // Column view: the pane's address follows the deepest folder opened

    internal async Task<List<FileRow>> ColumnRowsAsync(Location location, string folder)
    {
        var ops = location.Ops;
        var entries = await Task.Run(() => ListedAsync(ops, folder));
        var drives = !location.IsRemote && folder.Length == 0;
        var filter = Tab.Filter;
        return entries.Where(e => drives || App.ShowHidden || !e.IsHidden)
            .Where(e => filter.Length == 0 || folder != CurrentPath || e.Name.Contains(filter, StringComparison.CurrentCultureIgnoreCase))
            .Select(e => new FileRow(e, drives, location.IsRemote)).ToList();
    }

    internal void FollowColumns(string folder)
    {
        if (folder != CurrentPath) _ = NavigateAsync(Location, folder);
        else SelectionMoved();
    }

    // Size

    /// <summary>Ctrl + and Ctrl -: this pane's rows, names and icons, larger or smaller. New panes start at the last size chosen.</summary>
    public void ZoomBy(int direction) => SetZoom(direction == 0 ? 1 : Zoom.Next(_zoom, direction));

    void SetZoom(double factor)
    {
        if (Math.Abs(factor - _zoom) < 0.001) return;
        _zoom = factor;
        App.Settings.Set("zoom", factor);
        ApplyZoom();
        Say(Math.Abs(factor - 1) < 0.001 ? "Normal size" : $"Size {factor:P0}");
        _host.PaneChanged(this);
    }

    void ApplyZoom()
    {
        Zoom.SetFactor(this, _zoom);
        _grid.RowHeight = Math.Round(26 * _zoom);
    }

    void OnWheelZoom(object? sender, PointerWheelEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.Control || e.Delta.Y == 0) return;
        ZoomBy(e.Delta.Y > 0 ? 1 : -1);
        e.Handled = true;
    }

    // Quick Look

    QuickLook? _look;

    /// <summary>Space (F3 with commander keys): a look at the selected file, or away with it if it's up.</summary>
    public void ToggleQuickLook()
    {
        if (_look != null) { _look.Close(); return; }
        if (CurrentRow is not { } row || TopLevel.GetTopLevel(this) is not Window window) return;
        if (Location is Location.Remote { Session.IsAlive: false } || row.IsDrive) return;
        _look = new QuickLook(this);
        _look.Closed += (_, _) => { _look = null; FocusView(); };
        _look.Show(window);
    }

    internal QuickLook? Looking => _look;

    /// <summary>Selects the item before or after this one, for whoever is showing one at a time.</summary>
    internal FileRow? StepSelection(int by)
    {
        if (_columns is { IsVisible: true }) return _columns.Step(by);
        var rows = ViewRows();
        var i = CurrentRow is { } now ? rows.IndexOf(now) : -1;
        if (i < 0 || i + by < 0 || i + by >= rows.Count) return null;
        _grid.SelectedItem = rows[i + by];
        Reveal(rows[i + by]);
        return rows[i + by];
    }

    // What the views share with the list

    /// <summary>The pane's own keys, for a view that isn't the list. True when the key meant something.</summary>
    internal bool HandleKey(KeyEventArgs e)
    {
        OnGridKeyDown(this, e);
        return e.Handled;
    }

    internal void WatchForDrag(PointerPressedEventArgs e) => _dragStart = e.GetCurrentPoint(this).Properties.IsLeftButtonPressed ? e.GetPosition(this) : null;
    internal void DragMoved(PointerEventArgs e) => OnPointerMoved(this, e);
    internal void DragEnded() => _dragStart = null;

    internal void CommitRename(FileRow row, string name)
    {
        name = name.Trim();
        if (name.Length > 0 && name != row.Name) _ = RenameAsync(row, name);
    }

    internal void TypeAhead(TextInputEventArgs e, List<FileRow> rows, Action<FileRow> pick)
    {
        if (e.Source is TextBox || string.IsNullOrEmpty(e.Text) || e.Text == " " || (e.Text == "/" && App.CommanderKeys)) return;
        var now = DateTime.UtcNow;
        _typeAhead = (now - _typeAheadAt).TotalSeconds < 1 ? _typeAhead + e.Text : e.Text;
        _typeAheadAt = now;
        if (rows.FirstOrDefault(r => r.Name.StartsWith(_typeAhead, StringComparison.CurrentCultureIgnoreCase)) is { } match) pick(match);
        e.Handled = true;
    }
}
