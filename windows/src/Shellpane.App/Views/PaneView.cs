using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia.Platform.Storage;
using Shellpane.App.Dialogs;
using Shellpane.App.Services;
using Shellpane.App.Theme;
using Shellpane.Core;
using Shellpane.Core.Sftp;
using Shellpane.Core.Ssh;
using Shellpane.Core.Storage;
using Shellpane.Core.Transfer;

namespace Shellpane.App.Views;

/// <summary>What a pane needs from the window around it.</summary>
public interface IPaneHost
{
    AppServices App { get; }
    /// <summary>Where F5 and F6 send things: the pane the person used before this one, else the next one.</summary>
    PaneView? OtherPane(PaneView from);
    /// <summary>The other pane, when there's exactly one.</summary>
    PaneView? OnlyOtherPane(PaneView from);
    /// <summary>What's selected in a pane changed.</summary>
    void SelectionChanged(PaneView pane);
    void PaneActivated(PaneView pane);
    void ClosePane(PaneView pane);
    void Split(PaneView pane, Edge edge);
    void ShowSync(PaneView pane);
    void ShowInfo(PaneView pane, FileRow row);
    /// <summary>Dims the window and lets the person pick a pane or tab that <paramref name="request"/> allows; null when they don't.</summary>
    Task<PickedPlace?> PickPlaceAsync(PaneView from, PickRequest request);
    /// <summary>A pane (or one of its tabs) is being dragged somewhere else in the window.</summary>
    void BeginMove(PaneView pane, PaneTab? tab, PointerEventArgs e);
    /// <summary>A pane shows something else now, for remembering between launches and for what follows the active pane.</summary>
    void PaneChanged(PaneView pane);
    /// <summary>A server's connection was opened again: every pane on the old one moves to the new one.</summary>
    void Reconnected(RemoteSession old, RemoteSession fresh);
    /// <summary>Opens a favorite folder in the active pane (connecting first if it's on a server).</summary>
    Task OpenBookmarkAsync(Bookmark bookmark, bool newTab = false);
}

/// <summary>A place a tab has been, for Back and Forward.</summary>
public sealed record Visit(Location Location, string Path);

/// <summary>One tab: where it is and how it got there.</summary>
public sealed class PaneTab
{
    public PaneTab(Location location, string path)
    {
        Location = location;
        Path = path;
    }

    public Location Location { get; set; }
    public string Path { get; set; }
    public Stack<Visit> Back { get; } = new();
    public Stack<Visit> Forward { get; } = new();
    public string Filter { get; set; } = "";
    public string? SelectedName { get; set; }
    /// <summary>Folders opened in place in the list (▸), with what's in them.</summary>
    public Dictionary<string, List<FileEntry>> Open { get; set; } = new();
    /// <summary>Brought back from the last launch: a folder that has gone since then becomes the home folder.</summary>
    public bool Restored { get; set; }

    public string Title
    {
        get
        {
            var name = Location.Ops.LastComponent(Path);
            if (Location is Location.Start) return "New Pane";
            if (Path.Length == 0) name = "This PC";
            else if (Location is Location.Remote r && Path == r.Session.Home) name = "~";
            return Location is Location.Remote rr ? $"{rr.Session.Label}: {name}" : name;
        }
    }
}

/// <summary>Files copied with Ctrl+C, waiting for Ctrl+V in any pane.</summary>
public static class FileClipboard
{
    public static (Location Location, List<FileEntry> Entries)? Contents { get; set; }
    /// <summary>Ctrl+X: pasting moves rather than copies.</summary>
    public static bool Cut { get; set; }
    /// <summary>The paths Shellpane last put on Windows' clipboard, to tell them from files copied in Explorer since.</summary>
    public static HashSet<string>? SystemPaths { get; set; }
}

public sealed partial class PaneView : UserControl
{
    readonly IPaneHost _host;
    readonly List<PaneTab> _tabs = [];
    int _current;
    readonly RowCollection<FileRow> _rows = [];
    List<FileEntry> _all = [];
    CancellationTokenSource? _loading;
    string _typeAhead = "";
    DateTime _typeAheadAt;
    Point? _dragStart;

    // Parts
    readonly StackPanel _tabStrip = new() { Orientation = Orientation.Horizontal, Spacing = 2 };
    readonly Border _colourBar = new() { Height = 3 };
    readonly TextBox _pathBox = new() { VerticalAlignment = VerticalAlignment.Stretch, IsVisible = false, MinHeight = 30 };
    /// <summary>File Explorer's address bar: the path as clickable parts; click beside them (or Ctrl+L, Alt+D, F4) to type.</summary>
    readonly StackPanel _crumbs = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    readonly Border _crumbBar = new() { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), MinHeight = 30, Padding = new Thickness(4, 0), Cursor = new Cursor(StandardCursorType.Ibeam) };
    bool _settingFindText;
    DispatcherTimer? _findDelay;
    readonly TextBox _filterBox = new() { Watermark = "Filter", Width = 160, IsVisible = false, VerticalAlignment = VerticalAlignment.Center };
    readonly DataGrid _grid;
    readonly TextBlock _status = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
    readonly Border _overlay = new() { IsVisible = false };
    readonly TextBlock _overlayText = new() { TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, MaxWidth = 360 };
    readonly Button _overlayButton = new() { HorizontalAlignment = HorizontalAlignment.Center, IsVisible = false };
    readonly Button _backButton, _forwardButton, _upButton;
    readonly Button _starButton, _copyPathButton;
    readonly Border _frame = new() { BorderThickness = new Thickness(1) };
    DataGridColumn? _kindColumn, _permissionsColumn, _folderColumn;
    /// <summary>File Explorer's search box: this folder and every folder below it.</summary>
    readonly TextBox _findBox = new() { Width = 180, VerticalAlignment = VerticalAlignment.Stretch, MinHeight = 30, Margin = new Thickness(6, 0, 0, 0) };
    SearchState? _search;

    /// <summary>A Ctrl+F search running or shown in this pane.</summary>
    sealed class SearchState(string query)
    {
        public string Query { get; } = query;
        public CancellationTokenSource Cancel { get; } = new();
        public Dictionary<string, string> Folders { get; } = new();
        public bool Running { get; set; } = true;
        public SearchSummary? Summary { get; set; }
        public string Progress { get; set; } = "";
        public DateTime LastProgress { get; set; }
        public string? Problem { get; set; }
    }

    public PaneView(IPaneHost host, Location location, string path) : this(host, [new PaneTab(location, path)]) { }

    /// <summary>A pane with these tabs: remembered from last time, or dragged out of another pane.</summary>
    public PaneView(IPaneHost host, IEnumerable<PaneTab> tabs, int current = 0, ViewMode view = ViewMode.List, double? zoom = null)
    {
        _host = host;
        Id = Guid.NewGuid();
        Focusable = true;
        _tabs.AddRange(tabs);
        _current = Math.Clamp(current, 0, _tabs.Count - 1);
        _viewMode = view;
        _zoom = zoom ?? App.Settings.Get("zoom", 1.0);
        Zoom.SetFactor(this, _zoom);

        _grid = BuildGrid();
        _backButton = Icons.Button(Icons.Back, "Back (Alt+Left arrow)", () => _ = GoBackAsync());
        _forwardButton = Icons.Button(Icons.Forward, "Forward (Alt+Right arrow)", () => _ = GoForwardAsync());
        _upButton = Icons.Button(Icons.Up, "Up to the parent folder (Alt+Up arrow)", () => _ = GoUpAsync());
        var reload = Icons.Button(Icons.Refresh, "Refresh (F5)", () => _ = ReloadAsync());

        _findBox.InnerLeftContent = Icons.Make(Icons.Search, 13, "SpTextMuted");
        ((Control)_findBox.InnerLeftContent).Margin = new Thickness(8, 0, 0, 0);
        _findBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { _findDelay?.Stop(); _ = RunSearchAsync(_findBox.Text ?? ""); e.Handled = true; }
            if (e.Key == Key.Escape) { ExitSearch(); e.Handled = true; }
            if (e.Key == Key.Down) { FocusView(); SelectIndex(0); e.Handled = true; }
        };
        // As in Explorer, the search starts a moment after you stop typing.
        _findBox.TextChanged += (_, _) =>
        {
            if (_settingFindText) return;
            _findDelay ??= new DispatcherTimer(TimeSpan.FromMilliseconds(600), DispatcherPriority.Normal, (_, _) =>
            {
                _findDelay!.Stop();
                var text = _findBox.Text ?? "";
                if (text.Trim().Length == 0) { if (_search != null) ExitSearch(keepFocus: true); }
                else if (_search?.Query != text.Trim()) _ = RunSearchAsync(text);
            });
            _findDelay.Stop();
            _findDelay.Start();
        };

        _pathBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { _ = CommitPathAsync(); e.Handled = true; }
            if (e.Key == Key.Escape) { ShowPath(); FocusView(); e.Handled = true; }
        };
        _pathBox.LostFocus += (_, _) => ShowPath();
        _pathBox.GotFocus += (_, _) => _pathBox.SelectAll();
        _crumbBar.Child = new ScrollViewer
        {
            Content = _crumbs, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
        };
        _crumbBar.Res(Border.BorderBrushProperty, "SpBorder");
        _crumbBar.LayoutUpdated += (_, _) =>
        {
            if (!_crumbsToEnd || _crumbBar.Child is not ScrollViewer sv || sv.Extent.Width <= 0) return;
            _crumbsToEnd = false;
            if (sv.Extent.Width > sv.Viewport.Width) sv.Offset = new Vector(sv.Extent.Width - sv.Viewport.Width, 0);
        };
        _crumbBar.Res(Border.BackgroundProperty, "SpBg");
        _crumbBar.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(_crumbBar).Properties.IsLeftButtonPressed && (e.Source == _crumbBar || e.Source is ScrollViewer or Avalonia.Controls.Presenters.ScrollContentPresenter)) EditPath();
        };
        _crumbBar.ContextRequested += (_, e) => { PathMenu().Open(_crumbBar); e.Handled = true; };
        _filterBox.TextChanged += (_, _) => ApplyFilter();
        _filterBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { ClearFilter(); e.Handled = true; }
            if (e.Key is Key.Enter or Key.Down) { FocusView(); SelectIndex(0); e.Handled = true; }
        };

        var newTab = Icons.Button(Icons.Plus, "New tab (Ctrl+T)", () => NewTab(), 12);
        var splitButton = Icons.Button(Icons.Split, "New pane on the right (Ctrl+\\)", () => _host.Split(this, Edge.Right), 14);
        var closeButton = Icons.Button(Icons.Close, "Close pane", () => _host.ClosePane(this), 12);
        var tabsRow = new DockPanel { LastChildFill = true, Margin = new Thickness(4, 2, 2, 0), Background = Brushes.Transparent };
        WatchForMoves(tabsRow);
        var right = new StackPanel { Orientation = Orientation.Horizontal };
        right.Children.Add(splitButton);
        right.Children.Add(closeButton);
        DockPanel.SetDock(right, Dock.Right);
        tabsRow.Children.Add(right);
        var tabScroll = new ScrollViewer { HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        var tabsAndPlus = new StackPanel { Orientation = Orientation.Horizontal };
        tabsAndPlus.Children.Add(_tabStrip);
        tabsAndPlus.Children.Add(newTab);
        tabScroll.Content = tabsAndPlus;
        tabsRow.Children.Add(tabScroll);

        var nav = new DockPanel { Margin = new Thickness(2, 2, 6, 6) };
        var navLeft = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 4, 0) };
        foreach (var b in new[] { _backButton, _forwardButton, _upButton, reload }) navLeft.Children.Add(b);
        DockPanel.SetDock(navLeft, Dock.Left);
        var navRight = new StackPanel { Orientation = Orientation.Horizontal };
        navRight.Children.Add(_filterBox);
        navRight.Children.Add(_findBox);
        DockPanel.SetDock(navRight, Dock.Right);
        _filterBox.Margin = new Thickness(6, 0, 0, 0);
        // Like a browser's address bar: ☆ adds this folder to Favorites, ★ means it's there (click again to take it out).
        _starButton = Icons.Button(Icons.Star, "Add this folder to Favorites (Ctrl+D)", () => _ = ToggleBookmarkAsync(), 15);
        _starButton.Margin = new Thickness(2, 0, 0, 0);
        DockPanel.SetDock(_starButton, Dock.Right);
        nav.Children.Add(navLeft);
        nav.Children.Add(navRight);
        nav.Children.Add(_starButton);
        _copyPathButton = Icons.Button(Icons.Copy, "Copy this folder's path", () => _ = CopyFolderPathAsync(), 13);
        DockPanel.SetDock(_copyPathButton, Dock.Right);
        nav.Children.Add(_copyPathButton);
        var address = new Grid();
        address.Children.Add(_crumbBar);
        address.Children.Add(_pathBox);
        nav.Children.Add(address);

        var header = new StackPanel();
        header.Children.Add(_colourBar);
        header.Children.Add(tabsRow);
        header.Children.Add(nav);
        header.Res(Panel.BackgroundProperty, "SpSurface");

        var statusRow = new DockPanel();
        DockPanel.SetDock(_statusRight, Dock.Right);
        statusRow.Children.Add(_statusRight);
        statusRow.Children.Add(_status);
        var statusBar = new Border { Padding = new Thickness(8, 3), Child = statusRow };
        _statusRight.Res(TextBlock.ForegroundProperty, "SpTextMuted");
        statusBar.Res(Border.BackgroundProperty, "SpSurface");
        _status.Res(TextBlock.ForegroundProperty, "SpTextMuted");

        var overlayStack = new StackPanel { Spacing = 10, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        overlayStack.Children.Add(_overlayTitle);
        overlayStack.Children.Add(_overlayText);
        overlayStack.Children.Add(_overlayButton);
        _overlay.Child = overlayStack;
        _overlay.Res(Border.BackgroundProperty, "SpBg");
        _overlayText.Res(TextBlock.ForegroundProperty, "SpTextMuted");

        var body = new Grid();
        body.Children.Add(_grid);
        body.Children.Add(_viewHost);
        body.Children.Add(_note);
        body.Children.Add(_startHost);
        body.Children.Add(_overlay);
        _note.Res(TextBlock.ForegroundProperty, "SpTextMuted");
        _startHost.Res(Border.BackgroundProperty, "SpBg");

        var root = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(statusBar, Dock.Bottom);
        root.Children.Add(header);
        root.Children.Add(statusBar);
        root.Children.Add(body);
        _frame.Child = root;
        _frame.Res(Border.BorderBrushProperty, "SpBorder");
        Content = _frame;

        AddHandler(GotFocusEvent, (_, _) => _host.PaneActivated(this), RoutingStrategies.Bubble);
        AddHandler(PointerPressedEvent, (_, _) => _host.PaneActivated(this), RoutingStrategies.Tunnel);
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);

        // The star follows Favorites changed anywhere (the sidebar, a tab's menu, another pane).
        AttachedToVisualTree += (_, _) => { App.SavedItemsChanged += UpdateStar; UpdateStar(); };
        DetachedFromVisualTree += (_, _) => App.SavedItemsChanged -= UpdateStar;

        AddHandler(PointerWheelChangedEvent, OnWheelZoom, RoutingStrategies.Tunnel);
        ApplyZoom();
        ApplyViewMode();
        RenderTabs();
        _ = ReloadAsync();
    }

    public Guid Id { get; }
    AppServices App => _host.App;
    PaneTab Tab => _tabs[_current];
    public Location Location => Tab.Location;
    public string CurrentPath => Tab.Path;
    public IReadOnlyList<FileRow> Rows => _rows;
    public DataGrid Grid => _grid;
    /// <summary>No folder open yet: servers, folders and places to open.</summary>
    public bool IsStartPage => Location is Location.Start;
    public bool IsThisPCRoot => Location is Location.Local && CurrentPath.Length == 0 && OperatingSystem.IsWindows();

    /// <summary>Highlights the pane that keyboard commands go to.</summary>
    public void SetActive(bool active)
    {
        if (active) _frame.Res(Border.BorderBrushProperty, "SpAccent");
        else _frame.Res(Border.BorderBrushProperty, "SpBorder");
    }

    public void FocusList()
    {
        FocusView();
        if (_viewMode != ViewMode.Columns && _grid.SelectedItem == null && _rows.Count > 0) SelectIndex(0);
    }

    // The list

    DataGrid BuildGrid()
    {
        var grid = new DataGrid
        {
            AutoGenerateColumns = false,
            SelectionMode = DataGridSelectionMode.Extended,
            CanUserReorderColumns = true,
            CanUserResizeColumns = true,
            CanUserSortColumns = true,
            IsReadOnly = false,  // only the Name column, and only when a rename asks for it
            GridLinesVisibility = DataGridGridLinesVisibility.None,
            HeadersVisibility = DataGridHeadersVisibility.Column,
            RowHeight = 26,
            ItemsSource = _rows,
            Background = Brushes.Transparent,
        };
        var nameTemplate = new FuncDataTemplate<FileRow>((_, _) => new NameCell());
        // Rename in place, as in Explorer: F2 (or a new folder) edits the name right in the list.
        var editTemplate = new FuncDataTemplate<FileRow>((_, _) =>
        {
            var box = new TextBox { Margin = new Thickness(26, 0, 4, 0), Padding = new Thickness(4, 2), MinHeight = 22, VerticalAlignment = VerticalAlignment.Center };
            box.DataContextChanged += (_, _) => { if (box.DataContext is FileRow r) box.Text = r.Name; };
            box.AttachedToVisualTree += (_, _) => Dispatcher.UIThread.Post(() =>
            {
                box.Focus();
                var name = box.Text ?? "";
                var dot = box.DataContext is FileRow { IsDirectory: false } ? name.LastIndexOf('.') : -1;
                box.SelectionStart = 0;
                box.SelectionEnd = dot > 0 ? dot : name.Length;  // the name without its extension, as Explorer selects it
            });
            return box;
        });
        grid.Columns.Add(new DataGridTemplateColumn
        {
            Header = "Name", CellTemplate = nameTemplate, CellEditingTemplate = editTemplate, Width = new DataGridLength(1, DataGridLengthUnitType.Star),
            SortMemberPath = nameof(FileRow.Name), CustomSortComparer = RowComparer.ByName, MinWidth = 140, IsReadOnly = false,
        });
        grid.Columns.Add(_folderColumn = TextColumn("Found in", nameof(FileRow.Folder), r => r.Folder, 130, RowComparer.ByFolder));
        _folderColumn.IsVisible = false;
        // Explorer's details view: Name, Date modified, Type, Size.
        grid.Columns.Add(TextColumn("Date modified", nameof(FileRow.ModifiedText), r => r.ModifiedText, 140, RowComparer.ByDate));
        grid.Columns.Add(_kindColumn = TextColumn("Type", nameof(FileRow.TypeText), r => r.TypeText, 130, RowComparer.ByKind));
        grid.Columns.Add(TextColumn("Size", nameof(FileRow.SizeText), r => r.SizeText, 90, RowComparer.BySize, right: true));
        grid.Columns.Add(_permissionsColumn = TextColumn("Permissions", nameof(FileRow.Permissions), r => r.Permissions, 96, null, mono: true));

        grid.AddHandler(KeyDownEvent, OnGridKeyDown, RoutingStrategies.Tunnel);
        grid.BeginningEdit += OnBeginningEdit;
        grid.CellEditEnding += OnCellEditEnding;
        grid.AddHandler(TextInputEvent, OnGridTextInput, RoutingStrategies.Tunnel);
        grid.DoubleTapped += (_, e) =>
        {
            if (e.Source is Visual v && v.FindAncestorOfType<DataGridRow>() != null) _ = OpenSelectionAsync();
        };
        grid.SelectionChanged += (_, _) => SelectionMoved();
        grid.ContextRequested += (_, e) => ShowContextMenu(e, (e.Source as Visual)?.FindAncestorOfType<DataGridRow>()?.DataContext as FileRow, grid, r => _grid.SelectedItem = r);
        grid.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (e.GetCurrentPoint(grid).Properties.IsLeftButtonPressed && e.Source is Visual v && v.FindAncestorOfType<DataGridRow>() != null)
                _dragStart = e.GetPosition(this);
            else _dragStart = null;
        }, RoutingStrategies.Tunnel);
        grid.AddHandler(PointerMovedEvent, OnPointerMoved, RoutingStrategies.Tunnel);
        grid.AddHandler(PointerReleasedEvent, (_, _) => _dragStart = null, RoutingStrategies.Tunnel);
        return grid;
    }

    static DataGridTemplateColumn TextColumn(string header, string property, Func<FileRow, string> text, double width, System.Collections.IComparer? sort,
                                             bool right = false, bool mono = false)
    {
        var template = new FuncDataTemplate<FileRow>((_, _) =>
        {
            var t = new TextBlock
            {
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0),
                TextAlignment = right ? TextAlignment.Right : TextAlignment.Left, TextTrimming = TextTrimming.CharacterEllipsis,
            }.Zoomed(12);
            if (mono) t.FontFamily = Dialogs.Dialogs.Mono;
            t.DataContextChanged += (_, _) => t.Text = t.DataContext is FileRow r ? text(r) : "";
            t.Res(TextBlock.ForegroundProperty, "SpTextMuted");
            return t;
        });
        return new DataGridTemplateColumn
        {
            Header = header, CellTemplate = template, Width = new DataGridLength(width), SortMemberPath = sort == null ? null : property,
            CustomSortComparer = sort, CanUserSort = sort != null, IsReadOnly = true,
        };
    }

    void SelectIndex(int i)
    {
        if (_rows.Count == 0) return;
        i = Math.Clamp(i, 0, _rows.Count - 1);
        var row = ViewRows().ElementAtOrDefault(i) ?? _rows[i];
        _grid.SelectedItem = row;
        Reveal(row);
    }

    /// <summary>Rows in the order the grid shows them (it may be sorted by a column).</summary>
    List<FileRow> ViewRows()
    {
        if (_grid.CollectionView is { } view) return view.Cast<FileRow>().ToList();
        return _rows.ToList();
    }

    public List<FileRow> SelectedRows() => _viewMode == ViewMode.Columns && _columns != null && !IsSearching
        ? _columns.Selected : _grid.SelectedItems.OfType<FileRow>().ToList();

    /// <summary>The item a command on one item acts on.</summary>
    public FileRow? CurrentRow => _viewMode == ViewMode.Columns && _columns != null && !IsSearching ? _columns.Selected.LastOrDefault() : _grid.SelectedItem as FileRow;

    /// <summary>What a command acts on: the marked items, or else the selection.</summary>
    public List<FileEntry> Targets()
    {
        var marked = _rows.Where(r => r.IsMarked).ToList();
        var rows = marked.Count > 0 ? marked : SelectedRows();
        return rows.Where(r => !r.IsDrive).Select(r => r.Entry).ToList();
    }

    // Navigation

    public Task NavigateAsync(Location location, string path, bool remember = true)
    {
        var tab = Tab;
        var moved = tab.Location != location || tab.Path != path;
        if (remember && moved)
        {
            if (tab.Location is not Location.Start) tab.Back.Push(new Visit(tab.Location, tab.Path));  // there's no way back to an empty pane
            tab.Forward.Clear();
        }
        if (moved) tab.Open = new();
        tab.Restored = false;
        tab.SelectedName = null;
        tab.Location = location;
        tab.Path = path;
        EndSearch();
        ClearFilter(reload: false);
        return ReloadAsync();
    }

    // Find (Ctrl+F): files and folders by name, here and in every folder below, shown in this pane.

    public bool IsSearching => _search != null;

    public void StartFind()
    {
        var focused = _findBox.Focus();
        _findBox.SelectAll();
        KeyTrace.Log($"find: in {CurrentPath}, search box focused: {focused}, visible: {_findBox.IsEffectivelyVisible}");
    }

    void SetFindText(string text)
    {
        _settingFindText = true;
        _findBox.Text = text;
        _settingFindText = false;
    }

    public async Task RunSearchAsync(string query)
    {
        _search?.Cancel.Cancel();
        if (string.IsNullOrWhiteSpace(query)) { ExitSearch(); return; }
        var s = _search = new SearchState(query.Trim());
        KeyTrace.Log($"find: searching for “{s.Query}”");
        if ((_findBox.Text ?? "").Trim() != s.Query) SetFindText(query);
        _all = [];
        _rows.Clear();
        HideOverlay();
        UpdateColumns();
        UpdateStatus();
        var ops = Location.Ops;
        var root = CurrentPath;
        var options = new SearchOptions { Query = s.Query, IncludeHidden = App.ShowHidden };
        var everyDrive = IsThisPCRoot;
        try
        {
            s.Summary = await Task.Run(async () =>
            {
                // On This PC, as in Explorer: every drive in this PC, side by side (network drives are left out: too slow).
                var roots = everyDrive ? SearchableDrives() : [(root, "")];
                var summaries = await Task.WhenAll(roots.Select(r => Task.Run(() =>
                {
                    var (start, label) = r;
                    string Under(string relative) => label.Length == 0 ? relative : relative.Length == 0 ? label : label + "/" + relative;
                    return FileSearch.RunAsync(ops, start, options,
                        hits => Dispatcher.UIThread.Post(() => AddHits(s, label.Length == 0 ? hits : hits.Select(h => h with { RelativeFolder = Under(h.RelativeFolder) }).ToList())),
                        folder =>
                        {
                            s.Progress = Under(folder);
                            if ((DateTime.UtcNow - s.LastProgress).TotalMilliseconds < 150) return;
                            s.LastProgress = DateTime.UtcNow;
                            Dispatcher.UIThread.Post(() => { if (_search == s) UpdateStatus(); });
                        }, s.Cancel.Token);
                })));
                return new SearchSummary(summaries.Sum(x => x.Found), summaries.Sum(x => x.FoldersSearched), summaries.Any(x => x.Truncated),
                                         summaries.SelectMany(x => x.Unreadable).ToList());
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { s.Problem = e.Message; }
        s.Running = false;
        KeyTrace.Log($"find: “{s.Query}” in {root}: {s.Summary?.Found} found, {s.Summary?.FoldersSearched} folders, problem: {s.Problem ?? "none"}");
        Dispatcher.UIThread.Post(() =>
        {
            if (_search != s) return;
            if (s.Problem != null && _rows.Count == 0) ShowOverlay(s.Problem);
            UpdateStatus();
        });
    }

    void AddHits(SearchState s, IReadOnlyList<SearchHit> hits)
    {
        if (_search != s) return;
        var filter = Tab.Filter;
        foreach (var h in hits)
        {
            s.Folders[h.Entry.Path] = h.RelativeFolder;
            _all.Add(h.Entry);
            if (filter.Length == 0 || h.Entry.Name.Contains(filter, StringComparison.CurrentCultureIgnoreCase)) _rows.Add(MakeRow(h.Entry));
        }
        if (_grid.SelectedItem == null && _rows.Count > 0 && !_findBox.IsFocused) SelectIndex(0);
        UpdateStatus();
    }

    /// <summary>This PC's own drives that are ready, for searching all of them ("C:\\", "C:").</summary>
    static List<(string Root, string Label)> SearchableDrives()
    {
        var drives = new List<(string, string)>();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (d.DriveType is DriveType.Fixed or DriveType.Removable && d.IsReady)
                    drives.Add((d.RootDirectory.FullName, d.Name.TrimEnd('\\', '/')));
            }
            catch { }  // a drive that went away while we looked
        }
        return drives;
    }

    /// <summary>Back to the folder's own listing.</summary>
    public void ExitSearch() => ExitSearch(keepFocus: false);

    void ExitSearch(bool keepFocus)
    {
        var had = _search != null;
        EndSearch();
        if (!keepFocus) FocusView();
        if (had) _ = ReloadAsync();
    }

    void EndSearch()
    {
        _search?.Cancel.Cancel();
        _search = null;
        _findDelay?.Stop();
        if (!_findBox.IsFocused) SetFindText("");
        UpdateColumns();
    }

    /// <summary>A search result's folder, with the result selected.</summary>
    async Task ShowInFolderAsync(FileEntry entry)
    {
        await NavigateAsync(Location, Location.Ops.Parent(entry.Path));
        Select(entry.Name);
        FocusList();
    }

    /// <summary>Kind on this PC, permissions on a server; both only when the pane has room.</summary>
    void UpdateColumns()
    {
        var wide = Bounds.Width >= 640;
        if (_kindColumn != null) _kindColumn.IsVisible = wide && !Location.IsRemote;
        if (_permissionsColumn != null) _permissionsColumn.IsVisible = Location.IsRemote && Bounds.Width >= 560 && _search == null;
        if (_folderColumn != null) _folderColumn.IsVisible = _search != null;
        if (_search != null && _kindColumn != null) _kindColumn.IsVisible = false;
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        _findBox.Width = Math.Clamp(e.NewSize.Width * 0.28, 140, 280);  // the address bar keeps most of the row
        UpdateColumns();
    }

    /// <summary>The address bar's parts, as in Explorer: "This PC › C: › Users › me", or "server › / › var › www".</summary>
    internal List<(string Label, string Path)> Crumbs()
    {
        var parts = new List<(string, string)>();
        if (IsStartPage) return parts;
        if (Location is Location.Remote r)
        {
            parts.Add((r.Session.Label, r.Session.Home));
            parts.Add(("/", "/"));
            var acc = "";
            foreach (var segment in CurrentPath.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                acc += "/" + segment;
                parts.Add((segment, acc));
            }
            return parts;
        }
        if (OperatingSystem.IsWindows()) parts.Add(("This PC", ""));
        if (CurrentPath.Length == 0) return parts;
        var root = Path.GetPathRoot(CurrentPath) ?? "";
        if (root.Length > 0) parts.Add((DriveNames.Title(root), root));
        var path = root;
        foreach (var segment in CurrentPath[root.Length..].Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries))
        {
            path = Path.Combine(path, segment);
            parts.Add((segment, path));
        }
        return parts;
    }

    bool _crumbsToEnd;

    void RenderCrumbs()
    {
        _crumbs.Children.Clear();
        var parts = Crumbs();
        if (parts.Count == 0) _crumbs.Children.Add(new TextBlock { Text = "Type a path, or pick a place below", FontSize = 12.5, Margin = new Thickness(6, 3), IsHitTestVisible = false }.Res(TextBlock.ForegroundProperty, "SpTextMuted"));
        if (Location is Location.Remote on) _crumbs.Children.Add(Icons.Make(Icons.ForName(on.Session.Icon, Icons.Server), 13, Palette.ConnectionKey(on.Session.Colour)));
        for (var i = 0; i < parts.Count; i++)
        {
            var (label, path) = parts[i];
            if (i > 0)
            {
                var chevron = Icons.Make(Icons.Chevron, 10, "SpTextMuted");
                chevron.Margin = new Thickness(2, 0);
                _crumbs.Children.Add(chevron);
            }
            var b = new Button
            {
                Content = new TextBlock { Text = label, FontSize = 12.5 }, Padding = new Thickness(6, 3), Focusable = false,
                Background = Brushes.Transparent, BorderThickness = new Thickness(0), VerticalAlignment = VerticalAlignment.Center,
                Cursor = new Cursor(StandardCursorType.Arrow),
            };
            b.Classes.Add("flat");
            var target = path;
            b.Click += (_, _) => _ = NavigateAsync(Location, target);
            _crumbs.Children.Add(b);
        }
        // Long paths: keep the end (where you are) in view, once the parts have been measured.
        _crumbsToEnd = true;
    }

    void UpdateNavButtons()
    {
        _backButton.IsEnabled = Tab.Back.Count > 0;
        _forwardButton.IsEnabled = Tab.Forward.Count > 0;
        _upButton.IsEnabled = Location.Ops.Parent(CurrentPath) != CurrentPath;
        UpdateStar();
    }

    /// <summary>Fills the address bar's star when this folder is one of your Favorites.</summary>
    public void UpdateStar()
    {
        var isFavorite = FindBookmark(Tab) != null;
        _starButton.Content = Icons.Make(isFavorite ? Icons.StarFilled : Icons.Star, 15, isFavorite ? "SpAccentText" : null);
        ToolTip.SetTip(_starButton, isFavorite ? "Remove this folder from Favorites (Ctrl+D)" : "Add this folder to Favorites (Ctrl+D)");
    }

    /// <summary>The address bar as text, selected, ready to type (Ctrl+L, Alt+D, F4, or a click beside the path).</summary>
    public void EditPath()
    {
        _crumbBar.IsVisible = false;
        _pathBox.IsVisible = true;
        _pathBox.Text = IsThisPCRoot ? "This PC" : CurrentPath;
        _pathBox.Focus();
        _pathBox.SelectAll();
    }

    public void Select(string name)
    {
        if (_viewMode == ViewMode.Columns) _columns?.Select(name);
        var row = _rows.FirstOrDefault(r => r.Depth == 0 && r.Name == name) ?? _rows.FirstOrDefault(r => r.Name == name);
        if (row == null) { Tab.SelectedName = name; return; }
        _grid.SelectedItem = row;
        Reveal(row);
    }

    public async Task GoBackAsync()
    {
        if (Tab.Back.Count == 0) return;
        var v = Tab.Back.Pop();
        Tab.Forward.Push(new Visit(Location, CurrentPath));
        var from = Location.Ops.LastComponent(CurrentPath);
        await NavigateAsync(v.Location, v.Path, remember: false);
        Select(from);
    }

    public async Task GoForwardAsync()
    {
        if (Tab.Forward.Count == 0) return;
        var v = Tab.Forward.Pop();
        Tab.Back.Push(new Visit(Location, CurrentPath));
        await NavigateAsync(v.Location, v.Path, remember: false);
    }

    public async Task GoUpAsync()
    {
        var parent = Location.Ops.Parent(CurrentPath);
        if (parent == CurrentPath) return;
        var from = CurrentPath;
        Tab.SelectedName = null;
        await NavigateAsync(Location, parent);
        // Land on the folder we came from.
        var row = _rows.FirstOrDefault(r => string.Equals(r.Entry.Path.TrimEnd('\\', '/'), from.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase));
        if (row != null) { _grid.SelectedItem = row; Reveal(row); }
    }

    public async Task OpenSelectionAsync()
    {
        var row = CurrentRow;
        if (row == null) return;
        if (row.IsDirectory || row.IsDrive)
        {
            await NavigateAsync(Location, row.Entry.Path);
            FocusList();
            return;
        }
        if (Location is Location.Remote) await EditAsync(row.Entry);
        else
        {
            try { Launcher.Open(row.Entry.Path); }
            catch (Exception e) { await Dialogs.Dialogs.InformAsync($"Couldn't open “{row.Name}”", e.Message); }
        }
    }

    static MenuItem MenuEntry(string header, Action? action, string? icon = null, string? gesture = null)
    {
        var m = new MenuItem { Header = header, IsEnabled = action != null };
        if (icon != null) m.Icon = Icons.Make(icon, 14);
        if (gesture != null) m.InputGesture = KeyGesture.Parse(gesture);
        if (action != null) m.Click += (_, _) => action();
        return m;
    }

    /// <summary>Right-click on a tab: favorite folders, and what you can do with the tab.</summary>
    public ContextMenu TabMenu(int index)
    {
        var tab = _tabs[index];
        var isFavorite = FindBookmark(tab) != null;
        var items = new List<Control>
        {
            MenuEntry(isFavorite ? "Remove from Favorites" : "Add to Favorites", () => _ = ToggleBookmarkAsync(tab), Icons.Star, "Ctrl+D"),
            new MenuItem { Header = "Favorites", Icon = Icons.Make(Icons.Folder, 14), ItemsSource = FavoriteItems(index) },
            new Separator(),
            MenuEntry("New Tab", () => { GoToTab(index); NewTab(); }, Icons.Plus, "Ctrl+T"),
            MenuEntry("Duplicate Tab", () => { GoToTab(index); NewTab(tab.Location, tab.Path); }),
            MenuEntry("Close Tab", _tabs.Count > 1 ? () => { _current = index; CloseTab(); } : null, Icons.Close, "Ctrl+W"),
            MenuEntry("Close Other Tabs", _tabs.Count > 1 ? () => CloseOtherTabs(index) : null),
            new Separator(),
            MenuEntry("Copy Path", () => _ = CopyTextAsync(tab.Location is Location.Remote r ? $"{r.Session.Target.DisplayName}:{tab.Path}" : tab.Path)),
            MenuEntry("Open in Terminal", tab.Path.Length == 0 && !tab.Location.IsRemote ? null : () => { GoToTab(index); OpenTerminal(here: true); }, Icons.Terminal),
            MenuEntry("Reload", () => { GoToTab(index); _ = ReloadAsync(); }, Icons.Refresh, "Ctrl+R"),
        };
        return new ContextMenu { ItemsSource = items };
    }

    /// <summary>The Favorites menu: adding or removing this folder, then every favorite folder to open in the current tab.</summary>
    public ContextMenu FavoritesMenu() => FavoritesMenu(_current);

    ContextMenu FavoritesMenu(int index)
    {
        var tab = _tabs[index];
        var items = new List<Control>
        {
            MenuEntry(FindBookmark(tab) != null ? "Remove this folder from Favorites" : "Add this folder to Favorites", () => _ = ToggleBookmarkAsync(tab), Icons.Star, "Ctrl+D"),
            new Separator(),
        };
        items.AddRange(FavoriteItems(index));
        return new ContextMenu { ItemsSource = items };
    }

    /// <summary>Every favorite folder; picking one opens it in tab <paramref name="index"/> (connecting if it's on a server).</summary>
    List<Control> FavoriteItems(int index)
    {
        List<Bookmark> marks;
        try { marks = App.Bookmarks.All(); } catch { marks = []; }
        if (marks.Count == 0) return [MenuEntry("No favorites yet: add a folder with Ctrl+D", null)];
        var servers = SafeFavorites();
        return marks.Select(b =>
        {
            var where = b.Place switch
            {
                Place.Server sp when servers.TryGetValue(sp.FavoriteId, out var f) => $"{f.Name}: {b.Path}",
                Place.Alias a => $"{a.SshAlias}: {b.Path}",
                _ => b.Path.Length == 0 ? "This PC" : b.Path,
            };
            var bookmark = b;
            var item = MenuEntry(b.Name, () =>
            {
                GoToTab(index);
                _host.PaneActivated(this);
                _ = _host.OpenBookmarkAsync(bookmark);
            }, Icons.ForName(b.Icon, b.Place is Place.Local ? Icons.Folder : Icons.Server));
            ToolTip.SetTip(item, where);
            return (Control)item;
        }).ToList();
    }

    Dictionary<string, Favorite> SafeFavorites()
    {
        try { return App.Favorites.All().ToDictionary(f => f.Id); } catch { return []; }
    }

    async Task CopyTextAsync(string text)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } cb) await cb.SetTextAsync(text);
    }

    // Filter and marks

    void ShowFilter()
    {
        _filterBox.IsVisible = true;
        _filterBox.Focus();
    }

    void ApplyFilter()
    {
        Tab.Filter = _filterBox.Text ?? "";
        Fill();
    }

    void ClearFilter(bool reload = true)
    {
        var had = Tab.Filter.Length > 0;
        Tab.Filter = "";
        _filterBox.Text = "";
        _filterBox.IsVisible = false;
        var typing = _filterBox.IsFocused;
        if (had && reload) Fill();
        if (typing) FocusView();  // only take focus back from the filter box, never from another pane
    }

    void ToggleMarkAndAdvance()
    {
        var view = ViewRows();
        if (view.Count == 0) return;
        var row = _grid.SelectedItem as FileRow ?? view[0];
        if (!row.IsDrive) row.IsMarked = !row.IsMarked;
        var i = view.IndexOf(row);
        var next = view[Math.Min(i + 1, view.Count - 1)];
        _grid.SelectedItem = next;
        Reveal(next);
        UpdateStatus();
    }

    bool ClearMarks()
    {
        var any = false;
        foreach (var r in _rows.Where(r => r.IsMarked)) { r.IsMarked = false; any = true; }
        UpdateStatus();
        return any;
    }

    // Keyboard

    /// <summary>
    /// File Explorer's keys by default (F5 refresh, F2 rename, Backspace back, Ctrl+Shift+N new folder, Alt+Enter properties…).
    /// Settings › Keyboard switches to commander keys (F5 copy, F6 move, F7 new folder, F8 delete, Space marks).
    /// </summary>
    void OnGridKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Source is TextBox) return;  // renaming in place: the text box has the keys
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        var alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var plain = e.KeyModifiers == KeyModifiers.None;
        var commander = App.CommanderKeys;
        var handled = true;
        switch (e.Key)
        {
            // The same in both
            case Key.Enter when plain: _ = OpenSelectionAsync(); break;
            case Key.Enter when alt: ShowProperties(); break;
            case Key.Up when alt: _ = GoUpAsync(); break;
            case Key.Left when alt: _ = GoBackAsync(); break;
            case Key.Right when alt: _ = GoForwardAsync(); break;
            case Key.F2 when plain: BeginRename(); break;
            case Key.Delete when !ctrl && !alt: _ = DeleteAsync(permanently: shift); break;
            case Key.N when ctrl && shift: _ = NewFolderAsync(); break;
            case Key.L when ctrl:
            case Key.D when alt: EditPath(); break;
            case Key.E when ctrl: StartFind(); break;
            case Key.R when ctrl: _ = ReloadAsync(); break;
            case Key.C when ctrl && shift: _ = CopyPathAsync(); break;
            case Key.C when ctrl: _ = CopyToClipboardAsync(cut: false); break;
            case Key.X when ctrl: _ = CopyToClipboardAsync(cut: true); break;
            case Key.V when ctrl: _ = PasteAsync(); break;
            case Key.Home when plain && _viewMode != ViewMode.Columns: SelectIndex(0); break;
            case Key.End when plain && _viewMode != ViewMode.Columns: SelectIndex(_rows.Count - 1); break;
            case Key.Escape when plain:
                if (ClearMarks()) break;
                if (Tab.Filter.Length > 0) ClearFilter();
                else if (_search != null) ExitSearch();
                else handled = false;
                break;

            // Folders open in place in the list, as in Explorer's navigation pane: → opens one, ← closes it.
            case Key.Right when plain && !commander: handled = StepIn(); break;
            case Key.Left when plain && !commander: handled = StepOut(); break;

            // File Explorer
            case Key.Back when plain && !commander: _ = GoBackAsync(); break;
            case Key.F5 when plain && !commander: _ = ReloadAsync(); break;
            case Key.F3 when plain && !commander: StartFind(); break;
            case Key.F4 when plain && !commander: EditPath(); break;
            case Key.F6 when plain && !commander: FocusOtherPane(); break;

            // Commander
            case Key.Back when plain && commander:
            case Key.Left when plain && commander: _ = GoUpAsync(); break;
            case Key.Right when plain && commander:
                if (CurrentRow is { IsDirectory: true } or { IsDrive: true }) _ = OpenSelectionAsync(); else handled = false;
                break;
            case Key.F3 when plain && commander: ToggleQuickLook(); break;
            case Key.Space when plain && !commander: ToggleQuickLook(); break;
            case Key.F4 when plain && commander: _ = EditSelectionAsync(); break;
            case Key.F5 when plain && commander: _ = CopyToOtherPaneAsync(TransferMode.Copy); break;
            case Key.F6 when plain && commander: _ = CopyToOtherPaneAsync(TransferMode.Move); break;
            case Key.F7 when plain && commander: _ = NewFolderAsync(); break;
            case Key.F8 when plain && commander: _ = DeleteAsync(); break;
            case Key.Space when plain && commander:
            case Key.Insert when plain && commander: ToggleMarkAndAdvance(); break;
            case Key.Oem2 when plain && commander:  // "/"
            case Key.Divide when plain && commander: ShowFilter(); break;
            default: handled = false; break;
        }
        if (handled) e.Handled = true;
    }

    void FocusOtherPane()
    {
        if (_host.OtherPane(this) is PaneView other)
        {
            _host.PaneActivated(other);
            other.FocusList();
        }
    }

    /// <summary>Type the start of a name to jump to it.</summary>
    void OnGridTextInput(object? sender, TextInputEventArgs e)
    {
        TypeAhead(e, ViewRows(), match =>
        {
            _grid.SelectedItem = match;
            Reveal(match);
        });
    }

    // Commands

    bool CanWrite => !IsThisPCRoot && !IsStartPage;

    bool _editRequested;
    bool _firstListed;

    /// <summary>F2: the name becomes editable right in the list, as in Explorer.</summary>
    public void BeginRename()
    {
        if (!CanWrite || CurrentRow is not { } row || row.IsDrive) return;
        if (_viewMode == ViewMode.Icons) { _icons!.BeginRename(row); return; }
        if (_columns is { IsVisible: true }) { _ = RenameByDialogAsync(row); return; }
        try
        {
            _grid.ScrollIntoView(row, _grid.Columns[0]);
            _grid.CurrentColumn = _grid.Columns[0];
            _editRequested = true;
            if (!_grid.BeginEdit()) _editRequested = false;
        }
        catch (Exception e)
        {
            _editRequested = false;
            CrashGuard.Log("rename", e);
        }
    }

    async Task RenameByDialogAsync(FileRow row)
    {
        var name = await Dialogs.Dialogs.AskAsync("Rename", "", row.Name, "Rename", n => string.IsNullOrWhiteSpace(n) ? "" : null);
        if (name != null) CommitRename(row, name);
    }

    void OnBeginningEdit(object? sender, DataGridBeginningEditEventArgs e)
    {
        // Only F2 and New folder rename; a click on a selected name doesn't.
        if (!_editRequested || e.Column != _grid.Columns[0]) e.Cancel = true;
        _editRequested = false;
    }

    void OnCellEditEnding(object? sender, DataGridCellEditEndingEventArgs e)
    {
        if (e.EditAction != DataGridEditAction.Commit || e.Row.DataContext is not FileRow row || e.EditingElement is not TextBox box) return;
        var name = (box.Text ?? "").Trim();
        if (name.Length == 0 || name == row.Name) return;
        Dispatcher.UIThread.Post(() => _ = RenameAsync(row, name));
    }

    async Task RenameAsync(FileRow row, string name)
    {
        var problem = FileNames.ValidationError(name, !Location.IsRemote);
        if (problem != null) { await Dialogs.Dialogs.InformAsync($"Couldn't rename “{row.Name}”", problem); return; }
        var ops = Location.Ops;
        var to = ops.Join(ops.Parent(row.Entry.Path), name);
        try
        {
            await Task.Run(async () =>
            {
                // Only the case changes: on a disk that ignores case, the file itself is what's found there.
                var sameFile = string.Equals(to, row.Entry.Path, StringComparison.OrdinalIgnoreCase) && !ops.IsRemote;
                if (!sameFile && await ops.LstatAsync(to) != null) throw new IOException($"There's already something named “{name}” here.");
                await ops.RenameAsync(row.Entry.Path, to);
            });
            App.Log.Record(LogOperation.Rename, row.Entry.Path, message: "→ " + name, favoriteId: FavoriteId);
            Tab.SelectedName = name;
            await ReloadAsync();
            Select(name);
        }
        catch (Exception e)
        {
            App.Log.Record(LogOperation.Rename, row.Entry.Path, LogResult.Failed, e.Message, FavoriteId);
            await Dialogs.Dialogs.InformAsync($"Couldn't rename “{row.Name}”", e.Message);
        }
    }

    string? FavoriteId => (Location as Location.Remote)?.Session.FavoriteId;

    /// <summary>Ctrl+Shift+N: "New folder" (or "New folder (2)"…), straight into renaming it, as in Explorer.</summary>
    public async Task NewFolderAsync()
    {
        if (!CanWrite) return;
        var ops = Location.Ops;
        var here = CurrentPath;
        var name = "New folder";
        for (var n = 2; await ops.LstatAsync(ops.Join(here, name)) != null; n++) name = $"New folder ({n})";
        try
        {
            await Task.Run(() => ops.MkdirAsync(ops.Join(here, name)));
            App.Log.Record(LogOperation.Mkdir, ops.Join(here, name), favoriteId: FavoriteId);
            if (_search != null) EndSearch();
            Tab.SelectedName = name;
            await ReloadAsync();
            Select(name);
            FocusView();
            BeginRename();
        }
        catch (Exception e)
        {
            await Dialogs.Dialogs.InformAsync("Couldn't create the folder", e.Message);
        }
    }

    public async Task DeleteAsync(bool permanently = false)
    {
        var targets = Targets();
        if (targets.Count == 0 || !CanWrite) return;
        var what = targets.Count == 1 ? $"“{targets[0].Name}”" : $"{targets.Count} items";
        var remote = Location is Location.Remote r ? r.Session : null;
        var recycle = remote == null && !permanently && OperatingSystem.IsWindows();
        // As in Explorer: the Recycle Bin can be undone, so it doesn't ask; deleting for good does.
        if (!recycle)
        {
            var thing = targets.Count == 1 ? (targets[0].IsDirectory ? "this folder" : "this file") : $"these {targets.Count} items";
            var ok = await Dialogs.Dialogs.ConfirmAsync($"Are you sure you want to permanently delete {thing}?",
                remote != null ? $"{what} on {remote.Label}. Servers have no Recycle Bin: this can't be undone." : $"{what}. This can't be undone.",
                "Delete", danger: true);
            if (!ok) return;
        }
        var failures = new List<string>();
        var ops = Location.Ops;
        if (recycle)
        {
            try { await Task.Run(() => LocalOps.Trash(targets.Select(t => t.Path).ToList())); }
            catch (Exception e) { failures.Add(e.Message); }
        }
        else
        {
            foreach (var t in targets)
            {
                try
                {
                    await Task.Run(() => Tree.DeleteAsync(t.Path, ops));
                    App.Log.Record(LogOperation.Delete, t.Path, favoriteId: FavoriteId);
                }
                catch (Exception e)
                {
                    failures.Add($"{t.Name}: {e.Message}");
                    App.Log.Record(LogOperation.Delete, t.Path, LogResult.Failed, e.Message, FavoriteId);
                }
            }
        }
        var index = _grid.SelectedIndex;
        await ReloadAsync();
        SelectIndex(index);
        if (failures.Count > 0) await Dialogs.Dialogs.InformAsync($"Couldn't delete {what}", failures[0], string.Join("\n", failures));
    }

    void StartTransfer(TransferMode mode, List<FileEntry> entries, Location from, Location to, string folder) =>
        App.Transfers.Start(mode, entries, from, to, folder);

    /// <summary>
    /// Ctrl+C / Ctrl+X. Files on this PC also go on Windows' clipboard, so they paste in Explorer too; server files go on it
    /// as their paths.
    /// </summary>
    public async Task CopyToClipboardAsync(bool cut)
    {
        var targets = Targets();
        if (targets.Count == 0) return;
        FileClipboard.Contents = (Location, targets);
        FileClipboard.Cut = cut;
        var top = TopLevel.GetTopLevel(this);
        if (top?.Clipboard is not { } cb) return;
        try
        {
            if (Location.IsRemote)
            {
                await cb.SetTextAsync(string.Join(Environment.NewLine, targets.Select(t => t.Path)));
                return;
            }
            var items = new List<IStorageItem>();
            foreach (var t in targets)
            {
                IStorageItem? item = t.IsDirectory ? await top.StorageProvider.TryGetFolderFromPathAsync(t.Path)
                                                   : await top.StorageProvider.TryGetFileFromPathAsync(t.Path);
                if (item != null) items.Add(item);
            }
            var data = new DataObject();
            data.Set(DataFormats.Files, items);
            // Explorer reads this to tell a cut (move) from a copy.
            data.Set("Preferred DropEffect", BitConverter.GetBytes(cut ? 2 : 5));
            await cb.SetDataObjectAsync(data);
            FileClipboard.SystemPaths = targets.Select(t => t.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            // Windows' clipboard is busy or refused: Shellpane's own copy still pastes inside Shellpane.
        }
    }

    /// <summary>Ctrl+V: what was copied in Shellpane, or files copied in Explorer (uploaded if this is a server).</summary>
    async Task PasteAsync()
    {
        if (!CanWrite) return;
        var fromExplorer = await ExplorerFilesAsync();
        if (fromExplorer is { Count: > 0 } && (FileClipboard.SystemPaths == null || !fromExplorer.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(FileClipboard.SystemPaths)))
        {
            var entries = fromExplorer.Where(p => File.Exists(p) || Directory.Exists(p))
                .Select(p => Directory.Exists(p) ? LocalOps.Entry(new DirectoryInfo(p)) : LocalOps.Entry(new FileInfo(p))).ToList();
            if (entries.Count > 0) StartTransfer(TransferMode.Copy, entries, Location.ThisPC, Location, CurrentPath);
            return;
        }
        if (FileClipboard.Contents is not var (from, list)) return;
        var move = FileClipboard.Cut;
        StartTransfer(move ? TransferMode.Move : TransferMode.Copy, list, from, Location, CurrentPath);
        if (move) { FileClipboard.Contents = null; FileClipboard.Cut = false; }
    }

    async Task<List<string>?> ExplorerFilesAsync()
    {
        try
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is not { } cb) return null;
            var formats = await cb.GetFormatsAsync();
            if (!formats.Contains(DataFormats.Files)) return null;
            var data = await cb.GetDataAsync(DataFormats.Files);
            return data switch
            {
                IEnumerable<IStorageItem> items => items.Select(i => i.TryGetLocalPath()).OfType<string>().ToList(),
                IEnumerable<string> paths => paths.ToList(),
                _ => null,
            };
        }
        catch { return null; }
    }

    /// <summary>Alt+Enter: Windows' own Properties for files on this PC; Shellpane's for server files.</summary>
    public void ShowProperties()
    {
        var row = CurrentRow;
        var path = row?.Entry.Path ?? CurrentPath;
        if (!Location.IsRemote && path.Length > 0 && ShellVerbs.ShowProperties(path)) return;
        if (row != null) _host.ShowInfo(this, row);
    }

    public async Task CopyPathAsync()
    {
        var targets = Targets();
        var paths = targets.Count > 0 ? targets.Select(t => t.Path) : [CurrentPath];
        var text = string.Join(Environment.NewLine, paths.Select(p => Location is Location.Remote r ? $"{r.Session.Target.DisplayName}:{p}" : p));
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } cb) await cb.SetTextAsync(text);
    }

    async Task EditSelectionAsync()
    {
        if (CurrentRow is { IsDirectory: false, IsDrive: false } row) await EditAsync(row.Entry);
    }

    async Task EditAsync(FileEntry entry, Action<string>? with = null)
    {
        if (Location is Location.Remote r)
        {
            try { await App.Editing.EditAsync(entry, r.Session, with); }
            catch (Exception e) { await Dialogs.Dialogs.InformAsync($"Couldn't open “{entry.Name}”", e.Message); }
        }
        else
        {
            try { Launcher.Open(entry.Path, App.Settings.Get<string?>("default_editor", null)); }
            catch (Exception e) { await Dialogs.Dialogs.InformAsync($"Couldn't open “{entry.Name}”", e.Message); }
        }
    }

    /// <summary>The folder a terminal opens in: the selected one, or the one you're in.</summary>
    internal string TerminalFolder(bool here) => !here && SelectedRows() is [{ IsDirectory: true } or { IsDrive: true }] rows ? rows[0].Entry.Path : CurrentPath;

    /// <param name="chosen">Which terminal; null is the one in Options.</param>
    /// <param name="here">The folder you're in, whatever is selected.</param>
    public void OpenTerminal(Launcher.Terminal? chosen = null, bool here = false)
    {
        var terminal = chosen ?? Launcher.Parse(App.Settings.Get<string?>("windows_terminal", null));
        var folder = TerminalFolder(here);
        try
        {
            if (Location is Location.Remote r)
                Launcher.OpenRemoteTerminal(r.Session.Target, folder, App.SshConfigFile, terminal, r.Session.Label);
            else Launcher.OpenLocalTerminal(folder, terminal);
        }
        catch (Exception e) { _ = Dialogs.Dialogs.InformAsync("Couldn't open a terminal", e.Message); }
    }

    /// <summary>How a favorite remembers this place, so it can be opened again: a saved server, or a plain host for ssh.</summary>
    Place PlaceOf(Location location)
    {
        if (location is not Location.Remote { Session: var session }) return Place.ThisPC;
        if (session.FavoriteId is string id) return new Place.Server(id);
        if (App.Favorites.All().FirstOrDefault(f => f.Target == session.Target) is { } saved) return new Place.Server(saved.Id);
        // An address with a user or port of its own can't be found again by its host alone.
        if (session.Target == new SshTarget(session.Target.Host)) return new Place.Alias(session.Target.Host);
        throw new ValidationException($"Save {session.Target.DisplayName} as a server first (+ beside Servers), so Shellpane knows how to get back to it.");
    }

    Bookmark? FindBookmark(PaneTab tab)
    {
        try { return App.Bookmarks.Find(PlaceOf(tab.Location), tab.Path); } catch { return null; }
    }

    /// <summary>Adds the folder you're in to Favorites (nothing happens if it's already there).</summary>
    public Task AddCurrentFolderToFavoritesAsync() => FindBookmark(Tab) != null ? Task.CompletedTask : ToggleBookmarkAsync();

    /// <summary>Adds the tab's folder to Favorite Folders, or takes it out if it's there.</summary>
    public async Task ToggleBookmarkAsync(PaneTab? tab = null)
    {
        tab ??= Tab;
        try
        {
            if (FindBookmark(tab) is Bookmark b) { App.Bookmarks.Delete(b.Id); Say($"Removed “{b.Name}” from Favorites"); }
            else
            {
                App.Bookmarks.Add(PlaceOf(tab.Location), tab.Path, tab.Path.Length == 0 && !tab.Location.IsRemote ? "This PC" : null);
                Say($"Added “{tab.Title}” to Favorites");
            }
            App.NotifySavedItemsChanged();
        }
        catch (Exception e) { await Dialogs.Dialogs.InformAsync("Couldn't change Favorites", e.Message); }
    }

    public void ToggleHidden()
    {
        App.ShowHidden = !App.ShowHidden;
        _ = RefreshHiddenAsync();
    }

    public void RefreshHidden() => _ = RefreshHiddenAsync();

    Task RefreshHiddenAsync()
    {
        if (IsStartPage) return Task.CompletedTask;
        Fill(SelectedRows().Select(r => r.Entry.Path).ToHashSet());
        _columns?.Refresh();
        return Task.CompletedTask;
    }

    internal void ShowContextMenu(ContextRequestedEventArgs e, FileRow? clicked, Control at, Action<FileRow> select)
    {
        if (IsStartPage) return;
        // Right-clicking a row that isn't selected selects it, as in Explorer.
        if (clicked != null && !SelectedRows().Contains(clicked)) select(clicked);
        var row = CurrentRow;
        var hasTargets = Targets().Count > 0;
        var local = !Location.IsRemote;
        var file = row is { IsDirectory: false, IsDrive: false };
        var items = new List<Control>();
        void Add(string header, Action? action, string? icon = null, string? gesture = null) => items.Add(MenuEntry(header, action, icon, gesture));
        void Sep() { if (items.Count > 0 && items[^1] is not Separator) items.Add(new Separator()); }
        void AddTerminals(bool can)
        {
            Add("Open in Terminal", can ? () => OpenTerminal() : null, Icons.Terminal);
            if (!can) return;
            var each = Launcher.Installed.Select(t => MenuEntry(Launcher.Title(t), () => OpenTerminal(t))).ToList();
            if (each.Count > 1) items.Add(new MenuItem { Header = "Open in", ItemsSource = each });
        }
        if (row != null)
        {
            Add("Open", () => _ = OpenSelectionAsync(), null, "Enter");
            if (row.IsDirectory || row.IsDrive) Add("Open in new tab", () => NewTab(Location, row.Entry.Path));
            if (file && local) Add("Open with…", () => { try { ShellVerbs.OpenWith(row.Entry.Path); } catch (Exception ex) { _ = Dialogs.Dialogs.InformAsync("Couldn't open it", ex.Message); } });
            if (file && !local)
            {
                Add("Edit (saves back to the server)", () => _ = EditSelectionAsync(), Icons.Rename);
                Add("Edit with…", () => _ = EditAsync(row.Entry, ShellVerbs.OpenWith));
            }
            if (_search != null) Add("Open file location", () => _ = ShowInFolderAsync(row.Entry), Icons.Folder);
            if (file) Add("Quick Look", ToggleQuickLook, Icons.View, App.CommanderKeys ? "F3" : "Space");
            Sep();
            Add("Cut", hasTargets && CanWrite ? () => _ = CopyToClipboardAsync(cut: true) : null, Icons.Cut, "Ctrl+X");
            Add("Copy", hasTargets ? () => _ = CopyToClipboardAsync(cut: false) : null, Icons.Copy, "Ctrl+C");
        }
        Add("Paste", CanWrite ? () => _ = PasteAsync() : null, Icons.Paste, "Ctrl+V");
        if (row != null)
        {
            Add("Copy to…", hasTargets && CanWrite ? () => _ = CopyToOtherPaneAsync(TransferMode.Copy) : null, Icons.Transfer, App.CommanderKeys ? "F5" : null);
            Add("Move to…", hasTargets && CanWrite ? () => _ = CopyToOtherPaneAsync(TransferMode.Move) : null, null, App.CommanderKeys ? "F6" : null);
            Sep();
            Add("Rename", !row.IsDrive && CanWrite ? BeginRename : null, Icons.Rename, "F2");
            Add("Delete", hasTargets && CanWrite ? () => _ = DeleteAsync() : null, Icons.Delete, "Delete");
            Sep();
            if (row.IsDirectory) Add("Add to Favorites", () => _ = AddFavoriteAsync(row.Entry.Path), Icons.Star);
            Add("Copy as path", () => _ = CopyPathAsync(), null, "Ctrl+Shift+C");
            AddTerminals(true);
            Sep();
            Add("Properties", row.IsDrive && !OperatingSystem.IsWindows() ? null : ShowProperties, Icons.Properties, "Alt+Enter");
        }
        else
        {
            Add("New folder", CanWrite ? () => _ = NewFolderAsync() : null, Icons.NewFolder, "Ctrl+Shift+N");
            Add("Refresh", () => _ = ReloadAsync(), Icons.Refresh, App.CommanderKeys ? "Ctrl+R" : "F5");
            Sep();
            AddTerminals(CanWrite);
            if (local && CanWrite) Add("Show in Explorer", () => { try { Launcher.Reveal(CurrentPath); } catch (Exception ex) { _ = Dialogs.Dialogs.InformAsync("Couldn't open Explorer", ex.Message); } }, Icons.Folder);
        }
        var menu = new ContextMenu { ItemsSource = items };
        menu.Open(at);
        e.Handled = true;
    }

    /// <summary>Sort by a column, as Explorer's Sort menu does.</summary>
    public void SortBy(string header, bool descending)
    {
        var column = _grid.Columns.FirstOrDefault(c => c.Header as string == header);
        column?.Sort(descending ? System.ComponentModel.ListSortDirection.Descending : System.ComponentModel.ListSortDirection.Ascending);
        _sortColumn = header;
    }

    string _sortColumn = "Name";

    public void SortDirection(bool descending) => SortBy(_sortColumn, descending);

    public void ShowFilterBox() => ShowFilter();

    /// <summary>Paste from the command bar (focus is on the button, not the list).</summary>
    public Task PasteFromBarAsync() => PasteAsync();

    async Task AddFavoriteAsync(string path)
    {
        try
        {
            App.Bookmarks.Add(PlaceOf(Location), path);
            Say($"Added “{Location.Ops.LastComponent(path)}” to Favorites");
            App.NotifySavedItemsChanged();
        }
        catch (Exception e) { await Dialogs.Dialogs.InformAsync("Couldn't add it to Favorites", e.Message); }
    }

    // Drag and drop

    public const string DragFormat = "application/x-shellpane-entries";
    static readonly Dictionary<string, (PaneView Pane, List<FileEntry> Entries)> Drags = new();

    async void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        try { await StartDragAsync(e); }
        catch (Exception ex) { CrashGuard.Log("drag", ex); }  // a failed drag just doesn't happen
    }

    async Task StartDragAsync(PointerEventArgs e)
    {
        if (_dragStart is not Point start || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var p = e.GetPosition(this);
        if (Math.Abs(p.X - start.X) < 6 && Math.Abs(p.Y - start.Y) < 6) return;
        _dragStart = null;
        var entries = Targets();
        if (entries.Count == 0 || IsThisPCRoot) return;
        var key = Guid.NewGuid().ToString("N");
        Drags[key] = (this, entries);
        if (Location is Location.Remote { Session: var session } && OperatingSystem.IsWindows() && App.DragsOut)
        {
            // A server's files can be dropped in Explorer and other apps too: they're fetched when they land.
            e.Pointer.Capture(null);
            try { new VirtualFiles(session.Ops, entries, DragFormat, key).Drag(); }
            finally { Drags.Remove(key); }
            return;
        }
        var data = new DataObject();
        data.Set(DragFormat, key);
        if (!Location.IsRemote && TopLevel.GetTopLevel(this) is { } top)
        {
            // Files on this PC can be dropped in Explorer and other apps too.
            var items = new List<IStorageItem>();
            foreach (var t in entries)
            {
                IStorageItem? item = t.IsDirectory ? await top.StorageProvider.TryGetFolderFromPathAsync(t.Path)
                                                   : await top.StorageProvider.TryGetFileFromPathAsync(t.Path);
                if (item != null) items.Add(item);
            }
            if (items.Count > 0) data.Set(DataFormats.Files, items);
        }
        try { await DragDrop.DoDragDrop(e, data, DragDropEffects.Copy | DragDropEffects.Move); }
        finally { Drags.Remove(key); }
    }

    /// <summary>What's being dragged, when it comes from one of Shellpane's own panes.</summary>
    static (PaneView Pane, List<FileEntry> Entries)? Dragged(IDataObject data)
    {
        if (!data.Contains(DragFormat)) return null;
        var key = data.Get(DragFormat) switch { string s => s, byte[] bytes => System.Text.Encoding.UTF8.GetString(bytes).TrimEnd('\0'), _ => "" };
        return Drags.TryGetValue(key, out var drag) ? drag : null;
    }

    (Location, string)? DropTarget(DragEventArgs e)
    {
        if (!CanWrite) return null;
        if (e.Source is Visual v && v.FindAncestorOfType<DataGridRow>()?.DataContext is FileRow { IsDirectory: true } row)
            return (Location, row.Entry.Path);
        if (_viewMode == ViewMode.Icons && _icons?.HitTest(e.GetPosition(_icons)) is { IsDirectory: true } icon) return (Location, icon.Entry.Path);
        if (_viewMode == ViewMode.Columns && _columns?.FolderAt(e.Source) is { Length: > 0 } column) return (Location, column);
        return (Location, CurrentPath);
    }

    void OnDragOver(object? sender, DragEventArgs e)
    {
        var ours = e.Data.Contains(DragFormat);
        var files = e.Data.Contains(DataFormats.Files);
        if ((!ours && !files) || DropTarget(e) == null) { e.DragEffects = DragDropEffects.None; return; }
        e.DragEffects = e.KeyModifiers.HasFlag(KeyModifiers.Shift) && ours ? DragDropEffects.Move : DragDropEffects.Copy;
        if (ours && !e.KeyModifiers.HasFlag(KeyModifiers.Control) && Dragged(e.Data) is { } d &&
            d.Pane.Location.Ops.Identity == Location.Ops.Identity) e.DragEffects = DragDropEffects.Move;
    }

    void OnDrop(object? sender, DragEventArgs e)
    {
        try { Drop(e); }
        catch (Exception ex)
        {
            CrashGuard.Log("drop", ex);
            _ = Dialogs.Dialogs.InformAsync("Couldn't copy what was dropped", ex.Message);
        }
    }

    void Drop(DragEventArgs e)
    {
        if (DropTarget(e) is not var (to, folder)) return;
        if (Dragged(e.Data) is { } drag)
        {
            if (drag.Pane == this && folder == CurrentPath) return;  // dropped where it came from
            // Explorer's rule: on the same drive (or server) a drop moves, elsewhere it copies; Shift moves, Ctrl copies.
            var sameDrive = drag.Pane.Location.Ops.Identity == to.Ops.Identity &&
                            (to.IsRemote || string.Equals(Path.GetPathRoot(drag.Pane.CurrentPath), Path.GetPathRoot(folder), StringComparison.OrdinalIgnoreCase));
            var mode = e.KeyModifiers.HasFlag(KeyModifiers.Control) ? TransferMode.Copy
                : e.KeyModifiers.HasFlag(KeyModifiers.Shift) || sameDrive ? TransferMode.Move : TransferMode.Copy;
            StartTransfer(mode, drag.Entries, drag.Pane.Location, to, folder);
        }
        else if (e.Data.GetFiles() is { } items)
        {
            var entries = items.Select(i => i.TryGetLocalPath()).OfType<string>()
                .Select(p => Directory.Exists(p) ? LocalOps.Entry(new DirectoryInfo(p)) : LocalOps.Entry(new FileInfo(p))).ToList();
            if (entries.Count > 0) StartTransfer(TransferMode.Copy, entries, Location.ThisPC, to, folder);
        }
    }
}
