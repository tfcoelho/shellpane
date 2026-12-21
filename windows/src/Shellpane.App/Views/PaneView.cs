using System.Collections.ObjectModel;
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
using Shellpane.Core.Storage;
using Shellpane.Core.Transfer;

namespace Shellpane.App.Views;

/// <summary>What a pane needs from the window around it.</summary>
public interface IPaneHost
{
    AppServices App { get; }
    /// <summary>Where F5 and F6 send things: the pane the person used before this one, else the next one.</summary>
    PaneView? OtherPane(PaneView from);
    void PaneActivated(PaneView pane);
    void ClosePane(PaneView pane);
    void Split(PaneView pane, Edge edge);
    void ShowSync(PaneView pane);
    void ShowInfo(PaneView pane, FileRow row);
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

    public string Title
    {
        get
        {
            var name = Location.Ops.LastComponent(Path);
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

public sealed class PaneView : UserControl
{
    readonly IPaneHost _host;
    readonly List<PaneTab> _tabs = [];
    int _current;
    readonly ObservableCollection<FileRow> _rows = [];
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
    readonly Button _starButton;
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

    public PaneView(IPaneHost host, Location location, string path)
    {
        _host = host;
        Id = Guid.NewGuid();
        Focusable = true;
        _tabs.Add(new PaneTab(location, path));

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
            if (e.Key == Key.Down) { _grid.Focus(); SelectIndex(0); e.Handled = true; }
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
            if (e.Key == Key.Escape) { ShowPath(); _grid.Focus(); e.Handled = true; }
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
        _crumbBar.PointerPressed += (_, e) => { if (e.Source == _crumbBar || e.Source is ScrollViewer) EditPath(); };
        _filterBox.TextChanged += (_, _) => ApplyFilter();
        _filterBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { ClearFilter(); e.Handled = true; }
            if (e.Key is Key.Enter or Key.Down) { _grid.Focus(); SelectIndex(0); e.Handled = true; }
        };

        var newTab = Icons.Button(Icons.Plus, "New tab (Ctrl+T)", () => NewTab(), 12);
        var splitButton = Icons.Button(Icons.Split, "New pane on the right (Ctrl+\\)", () => _host.Split(this, Edge.Right), 14);
        var closeButton = Icons.Button(Icons.Close, "Close pane", () => _host.ClosePane(this), 12);
        var tabsRow = new DockPanel { LastChildFill = true, Margin = new Thickness(4, 2, 2, 0) };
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
        var address = new Grid();
        address.Children.Add(_crumbBar);
        address.Children.Add(_pathBox);
        nav.Children.Add(address);

        var header = new StackPanel();
        header.Children.Add(_colourBar);
        header.Children.Add(tabsRow);
        header.Children.Add(nav);
        header.Res(Panel.BackgroundProperty, "SpSurface");

        var statusBar = new Border { Padding = new Thickness(8, 3), Child = _status };
        statusBar.Res(Border.BackgroundProperty, "SpSurface");
        _status.Res(TextBlock.ForegroundProperty, "SpTextMuted");

        var overlayStack = new StackPanel { Spacing = 10, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        overlayStack.Children.Add(_overlayText);
        overlayStack.Children.Add(_overlayButton);
        _overlay.Child = overlayStack;
        _overlay.Res(Border.BackgroundProperty, "SpBg");
        _overlayText.Res(TextBlock.ForegroundProperty, "SpTextMuted");

        var body = new Grid();
        body.Children.Add(_grid);
        body.Children.Add(_overlay);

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
    public bool IsThisPCRoot => Location is Location.Local && CurrentPath.Length == 0 && OperatingSystem.IsWindows();

    /// <summary>Highlights the pane that keyboard commands go to.</summary>
    public void SetActive(bool active)
    {
        if (active) _frame.Res(Border.BorderBrushProperty, "SpAccent");
        else _frame.Res(Border.BorderBrushProperty, "SpBorder");
    }

    public void FocusList()
    {
        _grid.Focus();
        if (_grid.SelectedItem == null && _rows.Count > 0) SelectIndex(0);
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
        var nameTemplate = new FuncDataTemplate<FileRow>((_, _) =>
        {
            // Windows' own icon for the file, as in Explorer; the vector icon where Windows has none (or isn't there).
            var image = new Image { Width = 16, Height = 16, Margin = new Thickness(6, 0, 6, 0), IsVisible = false };
            RenderOptions.SetBitmapInterpolationMode(image, Avalonia.Media.Imaging.BitmapInterpolationMode.HighQuality);
            var icon = new PathIcon { Width = 16, Height = 16, Margin = new Thickness(6, 0, 6, 0) };
            icon.Bind(PathIcon.DataProperty, new Binding(nameof(FileRow.IconGeometry)));
            icon.DataContextChanged += (_, _) =>
            {
                if (icon.DataContext is not FileRow r) return;
                var shell = r.ShellIcon;
                image.Source = shell;
                image.IsVisible = shell != null;
                icon.IsVisible = shell == null;
                icon.Res(PathIcon.ForegroundProperty, r.IconBrushKey);  // a theme resource: follows light and dark mode
            };
            var text = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            text.Bind(TextBlock.TextProperty, new Binding(nameof(FileRow.Name)));
            text.Bind(TextBlock.FontWeightProperty, new Binding(nameof(FileRow.NameWeight)));
            text.Bind(TextBlock.ForegroundProperty, new Binding(nameof(FileRow.NameBrush)));
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            panel.Bind(OpacityProperty, new Binding(nameof(FileRow.RowOpacity)));
            panel.Children.Add(image);
            panel.Children.Add(icon);
            panel.Children.Add(text);
            return panel;
        });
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
        grid.Columns.Add(_folderColumn = TextColumn("Found in", nameof(FileRow.Folder), 130, RowComparer.ByFolder));
        _folderColumn.IsVisible = false;
        // Explorer's details view: Name, Date modified, Type, Size.
        grid.Columns.Add(TextColumn("Date modified", nameof(FileRow.ModifiedText), 140, RowComparer.ByDate));
        grid.Columns.Add(_kindColumn = TextColumn("Type", nameof(FileRow.TypeText), 130, RowComparer.ByKind));
        grid.Columns.Add(TextColumn("Size", nameof(FileRow.SizeText), 90, RowComparer.BySize, right: true));
        grid.Columns.Add(_permissionsColumn = TextColumn("Permissions", nameof(FileRow.Permissions), 96, null, mono: true));

        grid.AddHandler(KeyDownEvent, OnGridKeyDown, RoutingStrategies.Tunnel);
        grid.BeginningEdit += OnBeginningEdit;
        grid.CellEditEnding += OnCellEditEnding;
        grid.AddHandler(TextInputEvent, OnGridTextInput, RoutingStrategies.Tunnel);
        grid.DoubleTapped += (_, e) =>
        {
            if (e.Source is Visual v && v.FindAncestorOfType<DataGridRow>() != null) _ = OpenSelectionAsync();
        };
        grid.SelectionChanged += (_, _) => UpdateStatus();
        grid.ContextRequested += (_, e) => ShowContextMenu(e);
        grid.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (e.GetCurrentPoint(grid).Properties.IsLeftButtonPressed && e.Source is Visual v && v.FindAncestorOfType<DataGridRow>() != null)
                _dragStart = e.GetPosition(grid);
            else _dragStart = null;
        }, RoutingStrategies.Tunnel);
        grid.AddHandler(PointerMovedEvent, OnPointerMoved, RoutingStrategies.Tunnel);
        grid.AddHandler(PointerReleasedEvent, (_, _) => _dragStart = null, RoutingStrategies.Tunnel);
        return grid;
    }

    static DataGridTemplateColumn TextColumn(string header, string property, double width, System.Collections.IComparer? sort,
                                             bool right = false, bool mono = false)
    {
        var template = new FuncDataTemplate<FileRow>((_, _) =>
        {
            var t = new TextBlock
            {
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0), FontSize = 12,
                TextAlignment = right ? TextAlignment.Right : TextAlignment.Left, TextTrimming = TextTrimming.CharacterEllipsis,
            };
            if (mono) t.FontFamily = Dialogs.Dialogs.Mono;
            t.Bind(TextBlock.TextProperty, new Binding(property));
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
        _grid.ScrollIntoView(row, null);
    }

    /// <summary>Rows in the order the grid shows them (it may be sorted by a column).</summary>
    List<FileRow> ViewRows()
    {
        if (_grid.CollectionView is { } view) return view.Cast<FileRow>().ToList();
        return _rows.ToList();
    }

    public List<FileRow> SelectedRows() => _grid.SelectedItems.OfType<FileRow>().ToList();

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
        if (remember && (tab.Location != location || tab.Path != path))
        {
            tab.Back.Push(new Visit(tab.Location, tab.Path));
            tab.Forward.Clear();
        }
        tab.SelectedName = null;
        tab.Location = location;
        tab.Path = path;
        EndSearch();
        ClearFilter(reload: false);
        return ReloadAsync();
    }

    public async Task ReloadAsync()
    {
        _loading?.Cancel();
        var cts = _loading = new CancellationTokenSource();
        var tab = Tab;
        var keep = SelectedRows().Select(r => r.Name).ToHashSet();
        if (tab.SelectedName != null) keep.Add(tab.SelectedName);
        RenderTabs();
        ShowPath();
        UpdateNavButtons();
        if (_search is { } search)
        {
            // Reloading search results (after a rename, delete or copy) searches again.
            await RunSearchAsync(search.Query);
            return;
        }
        if (tab.Location is Location.Remote dead && !dead.Session.IsAlive)
        {
            ShowDisconnected(dead.Session);
            return;
        }
        try
        {
            var entries = await Task.Run(() => tab.Location.Ops.ListAsync(tab.Path));
            if (cts.IsCancellationRequested) return;
            _all = entries;
            HideOverlay();
            if (!_firstListed) StartupTrace.Mark($"pane listed {entries.Count} items in {tab.Path}");
            Fill(keep);
            if (!_firstListed) { StartupTrace.Mark("pane filled"); _firstListed = true; }
        }
        catch (Exception e) when (!cts.IsCancellationRequested)
        {
            _all = [];
            _rows.Clear();
            if (e is SftpConnectionClosedException && tab.Location is Location.Remote r) ShowDisconnected(r.Session);
            else ShowOverlay(e.Message);
        }
        UpdateStatus();
    }

    void Fill(ICollection<string>? keepSelected = null)
    {
        var showHidden = App.ShowHidden;
        var filter = Tab.Filter;
        var isDrives = IsThisPCRoot;
        var order = _search != null ? RowComparer.ByFolder : RowComparer.ByName;
        var rows = _all.Where(e => _search != null || showHidden || !e.IsHidden || isDrives)
                       .Where(e => filter.Length == 0 || e.Name.Contains(filter, StringComparison.CurrentCultureIgnoreCase))
                       .Select(e => MakeRow(e, isDrives))
                       .OrderBy(r => r, Comparer<FileRow>.Create((a, b) => order.Compare(a, b)))
                       .ToList();
        _rows.Clear();
        foreach (var r in rows) _rows.Add(r);
        if (keepSelected is { Count: > 0 })
        {
            var again = _rows.Where(r => keepSelected.Contains(r.Name)).ToList();
            if (again.Count > 0)
            {
                _grid.SelectedItems.Clear();
                foreach (var r in again) _grid.SelectedItems.Add(r);
                _grid.ScrollIntoView(again[0], null);
            }
        }
        UpdateStatus();
    }

    FileRow MakeRow(FileEntry e, bool isDrive = false)
    {
        var folder = _search != null && _search.Folders.TryGetValue(e.Path, out var f) ? f : "";
        if (_search != null)
        {
            folder = folder.Length == 0 ? "(here)" : Location.IsRemote ? folder : folder.Replace('/', Path.DirectorySeparatorChar);
        }
        return new FileRow(e, isDrive, Location.IsRemote) { Folder = folder };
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
        if (!keepFocus) _grid.Focus();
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

    void ShowOverlay(string text, string? button = null, Action? action = null)
    {
        _overlayText.Text = text;
        _overlayButton.IsVisible = button != null;
        _overlayButton.Content = button;
        _overlayButton.Click -= OverlayClick;
        _overlayAction = action;
        _overlayButton.Click += OverlayClick;
        _overlay.IsVisible = true;
    }

    Action? _overlayAction;
    void OverlayClick(object? s, RoutedEventArgs e) => _overlayAction?.Invoke();

    void HideOverlay() => _overlay.IsVisible = false;

    void ShowDisconnected(RemoteSession session)
    {
        var why = Shellpane.Core.Ssh.SshConnection.FailureFor(session.Client, session.Target.Host).Message;
        ShowOverlay($"The connection to {session.Label} closed.\n{why}", "Reconnect", () => _ = ReconnectAsync(session));
    }

    public void ShowConnecting(string label) => ShowOverlay($"Connecting to {label}…");
    public void ClearConnecting() { if (_overlayText.Text?.StartsWith("Connecting") == true) HideOverlay(); }

    async Task ReconnectAsync(RemoteSession session)
    {
        if (session.Reopen == null) return;
        ShowConnecting(session.Label);
        try
        {
            var fresh = await session.Reopen();
            foreach (var t in _tabs.Where(t => t.Location is Location.Remote r && r.Session == session)) t.Location = new Location.Remote(fresh);
            await ReloadAsync();
        }
        catch (Exception e)
        {
            ShowDisconnected(session);
            await ConnectionManager.ShowFailureAsync(session.Label, e);
        }
    }

    /// <summary>Panes on a session that was replaced (reconnected elsewhere) move to the new one.</summary>
    public void Rebind(RemoteSession old, RemoteSession fresh)
    {
        foreach (var t in _tabs.Where(t => t.Location is Location.Remote r && r.Session == old)) t.Location = new Location.Remote(fresh);
    }

    public bool Shows(RemoteSession s) => _tabs.Any(t => t.Location is Location.Remote r && r.Session == s);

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

    void ShowPath()
    {
        UpdateColumns();
        _pathBox.IsVisible = false;
        _crumbBar.IsVisible = true;
        _pathBox.Text = IsThisPCRoot ? "This PC" : CurrentPath;
        _colourBar.Res(Border.BackgroundProperty, Location is Location.Remote r ? Palette.ConnectionKey(r.Session.Colour) : "SpSurface");
        var folderName = IsThisPCRoot ? "This PC" : Location.Ops.LastComponent(CurrentPath);
        _findBox.Watermark = $"Search {(string.IsNullOrEmpty(folderName) || folderName == "/" ? Location.Title : folderName)}";
        ToolTip.SetTip(_crumbBar, Location is Location.Remote rr ? $"{rr.Session.Target.DisplayName}:{CurrentPath}" : (IsThisPCRoot ? "This PC" : CurrentPath));
        RenderCrumbs();
    }

    /// <summary>The address bar's parts, as in Explorer: "This PC › C: › Users › me", or "server › / › var › www".</summary>
    internal List<(string Label, string Path)> Crumbs()
    {
        var parts = new List<(string, string)>();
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
        if (root.Length > 0) parts.Add((DriveTitle(root), root));
        var path = root;
        foreach (var segment in CurrentPath[root.Length..].Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries))
        {
            path = Path.Combine(path, segment);
            parts.Add((segment, path));
        }
        return parts;
    }

    /// <summary>"Windows (C:)" or "Local Disk (C:)", as Explorer names a drive; "\\nas\media" for a share.</summary>
    static string DriveTitle(string root)
    {
        var letter = root.TrimEnd('\\', '/');
        if (!OperatingSystem.IsWindows() || letter.Length != 2) return letter.Length > 0 ? letter : root;
        try
        {
            var d = new DriveInfo(root);
            if (d.DriveType != DriveType.Network && d.IsReady && !string.IsNullOrEmpty(d.VolumeLabel)) return $"{d.VolumeLabel} ({letter})";
            return d.DriveType == DriveType.Network ? $"Network Drive ({letter})" : $"Local Disk ({letter})";
        }
        catch { return letter; }
    }

    bool _crumbsToEnd;

    void RenderCrumbs()
    {
        _crumbs.Children.Clear();
        var parts = Crumbs();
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

    void UpdateStatus()
    {
        var count = _rows.Count;
        var selected = _grid.SelectedItems.Count;
        var marked = _rows.Where(r => r.IsMarked).ToList();
        if (_search is { } s)
        {
            var found = $"{count} found for “{s.Query}”";
            _status.Text = s.Running
                ? $"Searching… {found}" + (s.Progress.Length > 0 ? $" · in {(Location.IsRemote ? s.Progress : s.Progress.Replace('/', Path.DirectorySeparatorChar))}" : "")
                : found + (s.Summary is { } sum ? $" in {sum.FoldersSearched} folder{(sum.FoldersSearched == 1 ? "" : "s")}" +
                    (sum.Truncated ? " (stopped at the first 5,000)" : "") +
                    (sum.Unreadable.Count > 0 ? $" · {sum.Unreadable.Count} couldn't be read" : "") : "") + " · Esc to go back";
            return;
        }
        // Explorer's status bar: "7 items    2 items selected  1.2 MB".
        var text = $"{count} item{(count == 1 ? "" : "s")}";
        var chosen = marked.Count > 0 ? marked : SelectedRows();
        if (chosen.Count > 0 && !IsThisPCRoot)
        {
            var files = chosen.Where(r => !r.IsDirectory).ToList();
            text += $"     {chosen.Count} item{(chosen.Count == 1 ? "" : "s")} {(marked.Count > 0 ? "marked" : "selected")}";
            if (files.Count > 0) text += $"  {Format.Size(files.Aggregate(0UL, (a, r) => a + (r.Entry.Attributes.Size ?? 0)))}";
        }
        if (Tab.Filter.Length > 0) text += $" · filtered by “{Tab.Filter}”";
        if (Location is Location.Remote r) text += $" · {r.Session.Target.DisplayName}";
        _status.Text = text;
    }

    async Task CommitPathAsync()
    {
        var typed = (_pathBox.Text ?? "").Trim();
        if (Location is Location.Remote r)
        {
            var path = RemotePath.Resolve(typed, CurrentPath, r.Session.Home, acceptsHostPrefix: true);
            await NavigateAsync(Location, path);
        }
        else
        {
            if (typed is "" or "This PC") { await NavigateAsync(Location, LocalOps.Root); _grid.Focus(); return; }
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var path = typed == "~" ? home : typed.StartsWith("~/") || typed.StartsWith("~\\") ? Path.Combine(home, typed[2..])
                : Path.IsPathRooted(typed) ? typed : Path.Combine(CurrentPath.Length == 0 ? home : CurrentPath, typed);
            try { path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path)); } catch { }
            if (File.Exists(path))
            {
                await NavigateAsync(Location, Path.GetDirectoryName(path) ?? path);
                Select(Path.GetFileName(path));
            }
            else await NavigateAsync(Location, path);
        }
        _grid.Focus();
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
        var row = _rows.FirstOrDefault(r => r.Name == name);
        if (row == null) { Tab.SelectedName = name; return; }
        _grid.SelectedItem = row;
        _grid.ScrollIntoView(row, null);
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
        if (row != null) { _grid.SelectedItem = row; _grid.ScrollIntoView(row, null); }
    }

    public async Task OpenSelectionAsync()
    {
        var row = _grid.SelectedItem as FileRow;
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

    // Tabs

    public void NewTab(Location? location = null, string? path = null)
    {
        EndSearch();
        _tabs.Insert(_current + 1, new PaneTab(location ?? Location, path ?? CurrentPath));
        _current++;
        _ = ReloadAsync();
    }

    public bool CloseTab()
    {
        if (_tabs.Count <= 1) return false;
        EndSearch();
        _tabs.RemoveAt(_current);
        _current = Math.Min(_current, _tabs.Count - 1);
        _ = ReloadAsync();
        return true;
    }

    public void SwitchTab(int delta)
    {
        if (_tabs.Count <= 1) return;
        Tab.SelectedName = (_grid.SelectedItem as FileRow)?.Name;
        EndSearch();
        _current = (_current + delta + _tabs.Count) % _tabs.Count;
        _filterBox.Text = Tab.Filter;
        _filterBox.IsVisible = Tab.Filter.Length > 0;
        _ = ReloadAsync();
    }

    void RenderTabs()
    {
        _tabStrip.Children.Clear();
        for (var i = 0; i < _tabs.Count; i++)
        {
            var index = i;
            var t = _tabs[i];
            var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            if (t.Location is Location.Remote r) label.Children.Add(Icons.Dot(r.Session.Colour, 7));
            else
            {
                // The folder's own icon, as on an Explorer tab.
                var shell = t.Path.Length == 0 ? ShellIcons.ForStock(ShellIcons.Stock.ThisPC) : ShellIcons.ForLocal(t.Path, true);
                label.Children.Add(Icons.Image(shell, Icons.Folder, 16, "SpAccentText"));
            }
            label.Children.Add(new TextBlock { Text = t.Title, MaxWidth = 200, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
            if (_tabs.Count > 1)
            {
                var x = Icons.Button(Icons.Close, "Close tab (Ctrl+W)", () => { _current = index; CloseTab(); }, 9);
                x.Padding = new Thickness(2);
                label.Children.Add(x);
            }
            var b = new Button
            {
                Content = label, Padding = new Thickness(10, 3, 6, 3), Focusable = false, CornerRadius = new CornerRadius(4, 4, 0, 0),
                BorderThickness = new Thickness(0),
            };
            if (i == _current) b.Res(Button.BackgroundProperty, "SpBg"); else b.Background = Brushes.Transparent;
            b.Click += (_, _) => GoToTab(index);
            b.ContextRequested += (_, e) =>
            {
                KeyTrace.Log($"tab menu: tab {index + 1} ({t.Title})");
                _host.PaneActivated(this);
                var menu = TabMenu(index);
                menu.Placement = PlacementMode.BottomEdgeAlignedLeft;
                menu.Open(b);
                e.Handled = true;
            };
            ToolTip.SetTip(b, t.Location is Location.Remote rt ? $"{rt.Session.Target.DisplayName}:{t.Path}" : (t.Path.Length == 0 ? "This PC" : t.Path));
            _tabStrip.Children.Add(b);
        }
    }

    void GoToTab(int index)
    {
        if (index == _current || index < 0 || index >= _tabs.Count) return;
        Tab.SelectedName = (_grid.SelectedItem as FileRow)?.Name;
        EndSearch();
        _current = index;
        _filterBox.Text = Tab.Filter;
        _filterBox.IsVisible = Tab.Filter.Length > 0;
        _ = ReloadAsync();
    }

    public int TabCount => _tabs.Count;
    public int CurrentTabIndex => _current;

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
            MenuEntry("Open in Terminal", tab.Path.Length == 0 && !tab.Location.IsRemote ? null : () => { GoToTab(index); OpenTerminal(); }, Icons.Terminal),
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

    void CloseOtherTabs(int keep)
    {
        var tab = _tabs[keep];
        EndSearch();
        _tabs.RemoveAll(t => t != tab);
        _current = 0;
        _ = ReloadAsync();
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
        if (typing) _grid.Focus();  // only take focus back from the filter box, never from another pane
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
        _grid.ScrollIntoView(next, null);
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
            case Key.Home when plain: SelectIndex(0); break;
            case Key.End when plain: SelectIndex(_rows.Count - 1); break;
            case Key.Escape when plain:
                if (ClearMarks()) break;
                if (Tab.Filter.Length > 0) ClearFilter();
                else if (_search != null) ExitSearch();
                else handled = false;
                break;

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
                if (_grid.SelectedItem is FileRow { IsDirectory: true } or FileRow { IsDrive: true }) _ = OpenSelectionAsync(); else handled = false;
                break;
            case Key.F3 when plain && commander: _ = ViewAsync(); break;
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
        if (e.Source is TextBox || string.IsNullOrEmpty(e.Text) || e.Text == " " || (e.Text == "/" && App.CommanderKeys)) return;
        var now = DateTime.UtcNow;
        _typeAhead = (now - _typeAheadAt).TotalSeconds < 1 ? _typeAhead + e.Text : e.Text;
        _typeAheadAt = now;
        var match = ViewRows().FirstOrDefault(r => r.Name.StartsWith(_typeAhead, StringComparison.CurrentCultureIgnoreCase));
        if (match != null)
        {
            _grid.SelectedItem = match;
            _grid.ScrollIntoView(match, null);
        }
        e.Handled = true;
    }

    // Commands

    bool CanWrite => !IsThisPCRoot;

    bool _editRequested;
    bool _firstListed;

    /// <summary>F2: the name becomes editable right in the list, as in Explorer.</summary>
    public void BeginRename()
    {
        if (!CanWrite || _grid.SelectedItem is not FileRow row || row.IsDrive ) return;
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
            await Task.Run(() => ops.RenameAsync(row.Entry.Path, to));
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
            _grid.Focus();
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

    public async Task CopyToOtherPaneAsync(TransferMode mode)
    {
        var targets = Targets();
        if (targets.Count == 0 || IsThisPCRoot) return;
        var other = _host.OtherPane(this);
        if (other == null)
        {
            await Dialogs.Dialogs.InformAsync("There's no other pane", "Open a second pane (Ctrl+\\) to copy between two places.");
            return;
        }
        if (other.IsThisPCRoot)
        {
            await Dialogs.Dialogs.InformAsync("Pick a folder first", "The other pane shows This PC. Open a drive or folder there, then copy.");
            return;
        }
        var verb = mode == TransferMode.Copy ? "Copy" : "Move";
        var what = targets.Count == 1 ? $"“{targets[0].Name}”" : $"{targets.Count} items";
        var where = other.Location.Ops.LastComponent(other.CurrentPath);
        var ok = await Dialogs.Dialogs.ConfirmAsync($"{verb} {what}?", $"To “{where}” on {other.Location.Title}.", verb);
        if (!ok) return;
        StartTransfer(mode, targets, Location, other.Location, other.CurrentPath);
        ClearMarks();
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
        if (from is Location.Remote r && !r.Session.IsAlive)
        {
            await Dialogs.Dialogs.InformAsync("Can't paste", "The server those files came from is no longer connected.");
            return;
        }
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
        var row = _grid.SelectedItem as FileRow;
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
        if (_grid.SelectedItem is FileRow { IsDirectory: false, IsDrive: false } row) await EditAsync(row.Entry);
    }

    async Task EditAsync(FileEntry entry)
    {
        if (Location is Location.Remote r)
        {
            try { await App.Editing.EditAsync(entry, r.Session); }
            catch (Exception e) { await Dialogs.Dialogs.InformAsync($"Couldn't open “{entry.Name}”", e.Message); }
        }
        else
        {
            try { Launcher.Open(entry.Path, App.Settings.Get<string?>("default_editor", null)); }
            catch (Exception e) { await Dialogs.Dialogs.InformAsync($"Couldn't open “{entry.Name}”", e.Message); }
        }
    }

    /// <summary>F3: a read-only look. Remote files are downloaded to a temp folder first.</summary>
    async Task ViewAsync()
    {
        if (_grid.SelectedItem is not FileRow { IsDirectory: false, IsDrive: false } row) return;
        try
        {
            if (Location is Location.Remote r)
            {
                var dir = Path.Combine(Path.GetTempPath(), "Shellpane", "view", Guid.NewGuid().ToString("N")[..8]);
                Directory.CreateDirectory(dir);
                var local = Path.Combine(dir, row.Name);
                await Task.Run(() => r.Session.Client.DownloadAsync(row.Entry.Path, local));
                File.SetAttributes(local, System.IO.FileAttributes.ReadOnly);
                Launcher.Open(local);
            }
            else Launcher.Open(row.Entry.Path);
        }
        catch (Exception e) { await Dialogs.Dialogs.InformAsync($"Couldn't open “{row.Name}”", e.Message); }
    }

    public void OpenTerminal()
    {
        var terminal = Launcher.Parse(App.Settings.Get<string?>("windows_terminal", null));
        try
        {
            if (Location is Location.Remote r)
                Launcher.OpenRemoteTerminal(r.Session.Target, CurrentPath, App.SshConfigFile, terminal, r.Session.Label);
            else Launcher.OpenLocalTerminal(CurrentPath, terminal);
        }
        catch (Exception e) { _ = Dialogs.Dialogs.InformAsync("Couldn't open a terminal", e.Message); }
    }

    static Place PlaceOf(Location location) => location is Location.Remote r
        ? (r.Session.FavoriteId is string id ? new Place.Server(id) : new Place.Alias(r.Session.Target.Host))
        : Place.ThisPC;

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
            if (FindBookmark(tab) is Bookmark b) App.Bookmarks.Delete(b.Id);
            else App.Bookmarks.Add(PlaceOf(tab.Location), tab.Path, tab.Path.Length == 0 && !tab.Location.IsRemote ? "This PC" : null);
            App.NotifySavedItemsChanged();
        }
        catch (Exception e) { await Dialogs.Dialogs.InformAsync("Couldn't change Favorites", e.Message); }
    }

    public void ToggleHidden()
    {
        App.ShowHidden = !App.ShowHidden;
        Fill(SelectedRows().Select(r => r.Name).ToList());
    }

    public void RefreshHidden() => Fill(SelectedRows().Select(r => r.Name).ToList());

    void ShowContextMenu(ContextRequestedEventArgs e)
    {
        // Right-clicking a row that isn't selected selects it, as in Explorer.
        if (e.Source is Visual v && v.FindAncestorOfType<DataGridRow>()?.DataContext is FileRow clicked && !_grid.SelectedItems.Contains(clicked))
            _grid.SelectedItem = clicked;
        var row = _grid.SelectedItem as FileRow;
        var hasTargets = Targets().Count > 0;
        var local = !Location.IsRemote;
        var file = row is { IsDirectory: false, IsDrive: false };
        var items = new List<Control>();
        void Add(string header, Action? action, string? icon = null, string? gesture = null) => items.Add(MenuEntry(header, action, icon, gesture));
        void Sep() { if (items.Count > 0 && items[^1] is not Separator) items.Add(new Separator()); }
        if (row != null)
        {
            Add("Open", () => _ = OpenSelectionAsync(), null, "Enter");
            if (row.IsDirectory || row.IsDrive) Add("Open in new tab", () => NewTab(Location, row.Entry.Path));
            if (file && local) Add("Open with…", () => { try { ShellVerbs.OpenWith(row.Entry.Path); } catch (Exception ex) { _ = Dialogs.Dialogs.InformAsync("Couldn't open it", ex.Message); } });
            if (file && !local) Add("Edit (saves back to the server)", () => _ = EditSelectionAsync(), Icons.Rename);
            if (_search != null) Add("Open file location", () => _ = ShowInFolderAsync(row.Entry), Icons.Folder);
            Sep();
            Add("Cut", hasTargets && CanWrite ? () => _ = CopyToClipboardAsync(cut: true) : null, Icons.Cut, "Ctrl+X");
            Add("Copy", hasTargets ? () => _ = CopyToClipboardAsync(cut: false) : null, Icons.Copy, "Ctrl+C");
        }
        Add("Paste", CanWrite ? () => _ = PasteAsync() : null, Icons.Paste, "Ctrl+V");
        if (row != null)
        {
            Add("Copy to other pane", hasTargets && CanWrite ? () => _ = CopyToOtherPaneAsync(TransferMode.Copy) : null, Icons.Transfer, App.CommanderKeys ? "F5" : null);
            Add("Move to other pane", hasTargets && CanWrite ? () => _ = CopyToOtherPaneAsync(TransferMode.Move) : null, null, App.CommanderKeys ? "F6" : null);
            Sep();
            Add("Rename", !row.IsDrive && CanWrite ? BeginRename : null, Icons.Rename, "F2");
            Add("Delete", hasTargets && CanWrite ? () => _ = DeleteAsync() : null, Icons.Delete, "Delete");
            Sep();
            if (row.IsDirectory) Add("Add to Favorites", () => _ = AddFavoriteAsync(row.Entry.Path), Icons.Star);
            Add("Copy as path", () => _ = CopyPathAsync(), null, "Ctrl+Shift+C");
            Add("Open in Terminal", OpenTerminal, Icons.Terminal);
            Sep();
            Add("Properties", row.IsDrive && !OperatingSystem.IsWindows() ? null : ShowProperties, Icons.Properties, "Alt+Enter");
        }
        else
        {
            Add("New folder", CanWrite ? () => _ = NewFolderAsync() : null, Icons.NewFolder, "Ctrl+Shift+N");
            Add("Refresh", () => _ = ReloadAsync(), Icons.Refresh, App.CommanderKeys ? "Ctrl+R" : "F5");
            Sep();
            Add("Open in Terminal", CanWrite ? OpenTerminal : null, Icons.Terminal);
            if (local && CanWrite) Add("Show in Explorer", () => { try { Launcher.Reveal(CurrentPath); } catch (Exception ex) { _ = Dialogs.Dialogs.InformAsync("Couldn't open Explorer", ex.Message); } }, Icons.Folder);
        }
        var menu = new ContextMenu { ItemsSource = items };
        menu.Open(_grid);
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
        if (_dragStart is not Point start || !e.GetCurrentPoint(_grid).Properties.IsLeftButtonPressed) return;
        var p = e.GetPosition(_grid);
        if (Math.Abs(p.X - start.X) < 6 && Math.Abs(p.Y - start.Y) < 6) return;
        _dragStart = null;
        var entries = Targets();
        if (entries.Count == 0 || IsThisPCRoot) return;
        var key = Guid.NewGuid().ToString("N");
        Drags[key] = (this, entries);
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

    (Location, string)? DropTarget(DragEventArgs e)
    {
        if (!CanWrite) return null;
        if (e.Source is Visual v && v.FindAncestorOfType<DataGridRow>()?.DataContext is FileRow { IsDirectory: true } row)
            return (Location, row.Entry.Path);
        return (Location, CurrentPath);
    }

    void OnDragOver(object? sender, DragEventArgs e)
    {
        var ours = e.Data.Contains(DragFormat);
        var files = e.Data.Contains(DataFormats.Files);
        if ((!ours && !files) || DropTarget(e) == null) { e.DragEffects = DragDropEffects.None; return; }
        e.DragEffects = e.KeyModifiers.HasFlag(KeyModifiers.Shift) && ours ? DragDropEffects.Move : DragDropEffects.Copy;
        if (ours && !e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Data.Get(DragFormat) is string k && Drags.TryGetValue(k, out var d) &&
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
        if (e.Data.Get(DragFormat) is string key && Drags.TryGetValue(key, out var drag))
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
