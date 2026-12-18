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
    readonly TextBox _pathBox = new() { VerticalAlignment = VerticalAlignment.Center, BorderThickness = new Thickness(0), Background = Brushes.Transparent };
    readonly TextBox _filterBox = new() { Watermark = "Filter", Width = 160, IsVisible = false, VerticalAlignment = VerticalAlignment.Center };
    readonly DataGrid _grid;
    readonly TextBlock _status = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
    readonly Border _overlay = new() { IsVisible = false };
    readonly TextBlock _overlayText = new() { TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, MaxWidth = 360 };
    readonly Button _overlayButton = new() { HorizontalAlignment = HorizontalAlignment.Center, IsVisible = false };
    readonly Button _backButton, _forwardButton, _upButton;
    readonly Border _frame = new() { BorderThickness = new Thickness(1) };
    DataGridColumn? _kindColumn, _permissionsColumn, _folderColumn;
    readonly TextBox _findBox = new()
    {
        Watermark = "Name or pattern (*.log), then Enter", VerticalAlignment = VerticalAlignment.Center,
    };
    readonly DockPanel _findBar = new() { IsVisible = false, Margin = new Thickness(8, 0, 6, 4) };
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
        _backButton = Icons.Button(Icons.Back, "Back (Alt+Left)", () => _ = GoBackAsync());
        _forwardButton = Icons.Button(Icons.Forward, "Forward (Alt+Right)", () => _ = GoForwardAsync());
        _upButton = Icons.Button(Icons.Up, "Enclosing folder (Backspace)", () => _ = GoUpAsync());
        var reload = Icons.Button(Icons.Refresh, "Reload (Ctrl+R)", () => _ = ReloadAsync());
        var filter = Icons.Button(Icons.Filter, "Filter (/)", ShowFilter);
        var find = Icons.Button(Icons.Search, "Find in subfolders (Ctrl+F)", StartFind);
        _findBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { _ = RunSearchAsync(_findBox.Text ?? ""); e.Handled = true; }
            if (e.Key == Key.Escape) { ExitSearch(); e.Handled = true; }
            if (e.Key == Key.Down) { _grid.Focus(); SelectIndex(0); e.Handled = true; }
        };

        _pathBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { _ = CommitPathAsync(); e.Handled = true; }
            if (e.Key == Key.Escape) { ShowPath(); _grid.Focus(); e.Handled = true; }
        };
        _pathBox.LostFocus += (_, _) => ShowPath();
        _pathBox.GotFocus += (_, _) => _pathBox.SelectAll();
        _pathBox.FontFamily = Dialogs.Dialogs.Mono;
        _pathBox.FontSize = 12;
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
        var star = Icons.Button(Icons.Star, "Favorite folders", () => { }, 13);
        star.Click += (_, _) =>
        {
            var menu = FavoritesMenu(_current);
            menu.Placement = PlacementMode.BottomEdgeAlignedRight;
            menu.Open(star);
        };
        right.Children.Add(star);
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

        var nav = new DockPanel { Margin = new Thickness(2, 0, 4, 2) };
        var navLeft = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var b in new[] { _backButton, _forwardButton, _upButton, reload }) navLeft.Children.Add(b);
        DockPanel.SetDock(navLeft, Dock.Left);
        var navRight = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        navRight.Children.Add(_filterBox);
        navRight.Children.Add(find);
        navRight.Children.Add(filter);
        DockPanel.SetDock(navRight, Dock.Right);
        nav.Children.Add(navLeft);
        nav.Children.Add(navRight);
        nav.Children.Add(_pathBox);

        // The find bar: its own row, so the path stays readable while searching.
        var findLabel = new TextBlock { Text = "Find here and in subfolders:", VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Margin = new Thickness(0, 0, 8, 0) };
        var closeFind = Icons.Button(Icons.Close, "Back to the folder (Esc)", ExitSearch, 11);
        DockPanel.SetDock(findLabel, Dock.Left);
        DockPanel.SetDock(closeFind, Dock.Right);
        _findBar.Children.Add(findLabel);
        _findBar.Children.Add(closeFind);
        _findBar.Children.Add(_findBox);

        var header = new StackPanel();
        header.Children.Add(_colourBar);
        header.Children.Add(tabsRow);
        header.Children.Add(nav);
        header.Children.Add(_findBar);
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
            IsReadOnly = true,
            GridLinesVisibility = DataGridGridLinesVisibility.None,
            HeadersVisibility = DataGridHeadersVisibility.Column,
            RowHeight = 26,
            ItemsSource = _rows,
            Background = Brushes.Transparent,
        };
        var nameTemplate = new FuncDataTemplate<FileRow>((_, _) =>
        {
            var icon = new PathIcon { Width = 16, Height = 16, Margin = new Thickness(6, 0, 6, 0) };
            icon.Bind(PathIcon.DataProperty, new Binding(nameof(FileRow.IconGeometry)));
            // A theme resource, so folder icons follow light and dark mode.
            icon.DataContextChanged += (_, _) => { if (icon.DataContext is FileRow r) icon.Res(PathIcon.ForegroundProperty, r.IconBrushKey); };
            var text = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            text.Bind(TextBlock.TextProperty, new Binding(nameof(FileRow.Name)));
            text.Bind(TextBlock.FontWeightProperty, new Binding(nameof(FileRow.NameWeight)));
            text.Bind(TextBlock.ForegroundProperty, new Binding(nameof(FileRow.NameBrush)));
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            panel.Bind(OpacityProperty, new Binding(nameof(FileRow.RowOpacity)));
            panel.Children.Add(icon);
            panel.Children.Add(text);
            return panel;
        });
        grid.Columns.Add(new DataGridTemplateColumn
        {
            Header = "Name", CellTemplate = nameTemplate, Width = new DataGridLength(1, DataGridLengthUnitType.Star),
            SortMemberPath = nameof(FileRow.Name), CustomSortComparer = RowComparer.ByName, MinWidth = 120,
        });
        grid.Columns.Add(_folderColumn = TextColumn("Found in", nameof(FileRow.Folder), 130, RowComparer.ByFolder));
        _folderColumn.IsVisible = false;
        grid.Columns.Add(TextColumn("Size", nameof(FileRow.SizeText), 84, RowComparer.BySize, right: true));
        grid.Columns.Add(TextColumn("Modified", nameof(FileRow.ModifiedText), 136, RowComparer.ByDate));
        grid.Columns.Add(_kindColumn = TextColumn("Kind", nameof(FileRow.Kind), 90, RowComparer.ByKind));
        grid.Columns.Add(_permissionsColumn = TextColumn("Permissions", nameof(FileRow.Permissions), 96, null, mono: true));

        grid.AddHandler(KeyDownEvent, OnGridKeyDown, RoutingStrategies.Tunnel);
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
            CustomSortComparer = sort, CanUserSort = sort != null,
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
            Fill(keep);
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
        return new FileRow(e, isDrive) { Folder = folder };
    }

    // Find (Ctrl+F): files and folders by name, here and in every folder below, shown in this pane.

    public bool IsSearching => _search != null;

    public void StartFind()
    {
        if (IsThisPCRoot)
        {
            _ = Dialogs.Dialogs.InformAsync("Open a drive or folder first", "Find looks in the folder this pane shows and every folder inside it.");
            return;
        }
        _findBar.IsVisible = true;
        _findBox.Focus();
        _findBox.SelectAll();
    }

    public async Task RunSearchAsync(string query)
    {
        _search?.Cancel.Cancel();
        if (string.IsNullOrWhiteSpace(query)) { ExitSearch(); return; }
        var s = _search = new SearchState(query.Trim());
        _findBar.IsVisible = true;
        if (_findBox.Text != query) _findBox.Text = query;
        _all = [];
        _rows.Clear();
        HideOverlay();
        UpdateColumns();
        UpdateStatus();
        var ops = Location.Ops;
        var root = CurrentPath;
        var options = new SearchOptions { Query = s.Query, IncludeHidden = App.ShowHidden };
        try
        {
            s.Summary = await Task.Run(() => FileSearch.RunAsync(ops, root, options,
                hits => Dispatcher.UIThread.Post(() => AddHits(s, hits)),
                folder =>
                {
                    s.Progress = folder;
                    if ((DateTime.UtcNow - s.LastProgress).TotalMilliseconds < 150) return;
                    s.LastProgress = DateTime.UtcNow;
                    Dispatcher.UIThread.Post(() => { if (_search == s) UpdateStatus(); });
                }, s.Cancel.Token));
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { s.Problem = e.Message; }
        s.Running = false;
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

    /// <summary>Back to the folder's own listing.</summary>
    public void ExitSearch()
    {
        var had = _search != null;
        EndSearch();
        _findBar.IsVisible = false;
        _grid.Focus();
        if (had) _ = ReloadAsync();
    }

    void EndSearch()
    {
        _search?.Cancel.Cancel();
        _search = null;
        _findBox.Text = "";
        _findBar.IsVisible = false;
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
        UpdateColumns();
    }

    void ShowPath()
    {
        UpdateColumns();
        _pathBox.Text = IsThisPCRoot ? "This PC" : CurrentPath;
        _colourBar.Res(Border.BackgroundProperty, Location is Location.Remote r ? Palette.ConnectionKey(r.Session.Colour) : "SpSurface");
        ToolTip.SetTip(_pathBox, Location is Location.Remote rr ? $"{rr.Session.Target.DisplayName}:{CurrentPath}  (Ctrl+L to type a path)" : "Ctrl+L to type a path");
    }

    void UpdateNavButtons()
    {
        _backButton.IsEnabled = Tab.Back.Count > 0;
        _forwardButton.IsEnabled = Tab.Forward.Count > 0;
        _upButton.IsEnabled = Location.Ops.Parent(CurrentPath) != CurrentPath;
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
                ? $"Searching… {found}" + (s.Progress.Length > 0 ? $" · in {s.Progress}" : "")
                : found + (s.Summary is { } sum ? $" in {sum.FoldersSearched} folder{(sum.FoldersSearched == 1 ? "" : "s")}" +
                    (sum.Truncated ? " (stopped at the first 5,000)" : "") +
                    (sum.Unreadable.Count > 0 ? $" · {sum.Unreadable.Count} couldn't be read" : "") : "") + " · Esc to go back";
            return;
        }
        var text = $"{count} item{(count == 1 ? "" : "s")}";
        if (marked.Count > 0) text += $" · {marked.Count} marked ({Format.Size(marked.Aggregate(0UL, (a, r) => a + (r.Entry.Attributes.Size ?? 0)))})";
        else if (selected > 1) text += $" · {selected} selected";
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

    public void EditPath()
    {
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
            MenuEntry(isFavorite ? "Remove from Favorite Folders" : "Add to Favorite Folders", () => _ = ToggleBookmarkAsync(tab), Icons.Star, "Ctrl+D"),
            new MenuItem { Header = "Favorite Folders", Icon = Icons.Make(Icons.Folder, 14), ItemsSource = FavoriteItems(index) },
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

    /// <summary>The ★ button: favorite folders to open in the current tab, and adding this one.</summary>
    ContextMenu FavoritesMenu(int index)
    {
        var tab = _tabs[index];
        var items = new List<Control>
        {
            MenuEntry(FindBookmark(tab) != null ? "Remove This Folder from Favorites" : "Add This Folder to Favorites", () => _ = ToggleBookmarkAsync(tab), Icons.Star, "Ctrl+D"),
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
        if (marks.Count == 0) return [MenuEntry("No favorite folders yet: add one with Ctrl+D", null)];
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

    void OnGridKeyDown(object? sender, KeyEventArgs e)
    {
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        var alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var plain = e.KeyModifiers == KeyModifiers.None;
        var handled = true;
        switch (e.Key)
        {
            case Key.Enter when plain: _ = OpenSelectionAsync(); break;
            case Key.Back when plain:
            case Key.Up when alt:
            case Key.Left when plain: _ = GoUpAsync(); break;
            case Key.Right when plain:
                if (_grid.SelectedItem is FileRow { IsDirectory: true } or FileRow { IsDrive: true }) _ = OpenSelectionAsync(); else handled = false;
                break;
            case Key.Left when alt: _ = GoBackAsync(); break;
            case Key.Right when alt: _ = GoForwardAsync(); break;
            case Key.F2 when plain: _ = RenameAsync(); break;
            case Key.F3 when plain: _ = ViewAsync(); break;
            case Key.F4 when plain: _ = EditSelectionAsync(); break;
            case Key.F5 when plain: _ = CopyToOtherPaneAsync(TransferMode.Copy); break;
            case Key.F6 when plain: _ = CopyToOtherPaneAsync(TransferMode.Move); break;
            case Key.F7 when plain: _ = NewFolderAsync(); break;
            case Key.F8 when plain:
            case Key.Delete when !ctrl && !alt: _ = DeleteAsync(permanently: shift); break;
            case Key.Space when plain:
            case Key.Insert when plain: ToggleMarkAndAdvance(); break;
            case Key.Escape when plain:
                if (ClearMarks()) break;
                if (Tab.Filter.Length > 0) ClearFilter();
                else if (_search != null) ExitSearch();
                break;
            case Key.Oem2 when plain:  // "/"
            case Key.Divide when plain: ShowFilter(); break;
            case Key.L when ctrl: EditPath(); break;
            case Key.R when ctrl: _ = ReloadAsync(); break;
            case Key.C when ctrl && shift: _ = CopyPathAsync(); break;
            case Key.C when ctrl: CopyToClipboard(); break;
            case Key.V when ctrl: _ = PasteAsync(); break;
            case Key.Home when plain: SelectIndex(0); break;
            case Key.End when plain: SelectIndex(_rows.Count - 1); break;
            default: handled = false; break;
        }
        if (handled) e.Handled = true;
    }

    /// <summary>Type the start of a name to jump to it.</summary>
    void OnGridTextInput(object? sender, TextInputEventArgs e)
    {
        if (string.IsNullOrEmpty(e.Text) || e.Text == " " || e.Text == "/") return;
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

    async Task RenameAsync()
    {
        if (!CanWrite || _grid.SelectedItem is not FileRow row || row.IsDrive) return;
        var ops = Location.Ops;
        var local = !Location.IsRemote;
        var name = await Dialogs.Dialogs.AskAsync($"Rename “{row.Name}”", "New name:", row.Name, "Rename",
            n => n == row.Name ? "" : FileNames.ValidationError(n, local), selectStem: !row.IsDirectory);
        if (name == null || name == row.Name) return;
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

    public async Task NewFolderAsync()
    {
        if (!CanWrite) return;
        var ops = Location.Ops;
        var suggestion = await FileNames.UniqueNameAsync("New folder", async n => await ops.LstatAsync(ops.Join(CurrentPath, n)) != null);
        var name = await Dialogs.Dialogs.AskAsync("New folder", $"In “{ops.LastComponent(CurrentPath)}”:", suggestion, "Create",
            n => FileNames.ValidationError(n, !Location.IsRemote));
        if (name == null) return;
        try
        {
            await Task.Run(() => ops.MkdirAsync(ops.Join(CurrentPath, name)));
            App.Log.Record(LogOperation.Mkdir, ops.Join(CurrentPath, name), favoriteId: FavoriteId);
            Tab.SelectedName = name;
            await ReloadAsync();
            Select(name);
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
        var ok = await Dialogs.Dialogs.ConfirmAsync(recycle ? $"Move {what} to the Recycle Bin?" : $"Delete {what} permanently?",
            remote != null ? $"Deleting on {remote.Label} can't be undone." : recycle ? "You can restore it from the Recycle Bin." : "This can't be undone.",
            recycle ? "Move to Recycle Bin" : "Delete", danger: !recycle);
        if (!ok) return;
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

    void CopyToClipboard()
    {
        var targets = Targets();
        if (targets.Count == 0) return;
        FileClipboard.Contents = (Location, targets);
    }

    async Task PasteAsync()
    {
        if (FileClipboard.Contents is not var (from, entries) || !CanWrite) return;
        if (from is Location.Remote r && !r.Session.IsAlive)
        {
            await Dialogs.Dialogs.InformAsync("Can't paste", "The server those files came from is no longer connected.");
            return;
        }
        StartTransfer(TransferMode.Copy, entries, from, Location, CurrentPath);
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
        catch (Exception e) { await Dialogs.Dialogs.InformAsync("Couldn't change Favorite Folders", e.Message); }
    }

    public void ToggleHidden()
    {
        App.ShowHidden = !App.ShowHidden;
        Fill(SelectedRows().Select(r => r.Name).ToList());
    }

    public void RefreshHidden() => Fill(SelectedRows().Select(r => r.Name).ToList());

    void ShowContextMenu(ContextRequestedEventArgs e)
    {
        var row = _grid.SelectedItem as FileRow;
        var menu = new ContextMenu();
        var items = new List<Control>();
        MenuItem Item(string header, Action action, string? gesture = null, bool enabled = true)
        {
            var m = new MenuItem { Header = header, IsEnabled = enabled };
            if (gesture != null) m.InputGesture = KeyGesture.Parse(gesture);
            m.Click += (_, _) => action();
            return m;
        }
        var hasTargets = Targets().Count > 0;
        if (row != null)
        {
            items.Add(Item("Open", () => _ = OpenSelectionAsync(), "Enter"));
            if (!row.IsDirectory && !row.IsDrive)
            {
                items.Add(Item(Location.IsRemote ? "Edit (saves back to the server)" : "Edit", () => _ = EditSelectionAsync(), "F4"));
                items.Add(Item("View", () => _ = ViewAsync(), "F3"));
            }
            items.Add(new Separator());
        }
        items.Add(Item("Copy to Other Pane", () => _ = CopyToOtherPaneAsync(TransferMode.Copy), "F5", hasTargets && CanWrite));
        items.Add(Item("Move to Other Pane", () => _ = CopyToOtherPaneAsync(TransferMode.Move), "F6", hasTargets && CanWrite));
        items.Add(Item("Copy", CopyToClipboard, "Ctrl+C", hasTargets));
        items.Add(Item("Paste", () => _ = PasteAsync(), "Ctrl+V", FileClipboard.Contents != null && CanWrite));
        items.Add(new Separator());
        items.Add(Item("Rename…", () => _ = RenameAsync(), "F2", row != null && !row.IsDrive && CanWrite));
        items.Add(Item("New Folder…", () => _ = NewFolderAsync(), "F7", CanWrite));
        items.Add(Item(Location.IsRemote ? "Delete…" : "Move to Recycle Bin…", () => _ = DeleteAsync(), "Delete", hasTargets && CanWrite));
        items.Add(new Separator());
        if (_search != null && row != null) items.Insert(0, Item("Show in Folder", () => _ = ShowInFolderAsync(row.Entry)));
        if (_search != null && row != null) items.Insert(1, new Separator());
        items.Add(Item("Copy Path", () => _ = CopyPathAsync(), "Ctrl+Shift+C"));
        if (row != null && !row.IsDrive) items.Add(Item("Get Info", () => _host.ShowInfo(this, row)));
        items.Add(Item("Open in Terminal", OpenTerminal));
        if (!Location.IsRemote && !IsThisPCRoot)
            items.Add(Item("Show in Explorer", () => Launcher.Reveal(row?.Entry.Path ?? CurrentPath)));
        menu.ItemsSource = items;
        menu.Open(_grid);
        e.Handled = true;
    }

    // Drag and drop

    public const string DragFormat = "application/x-shellpane-entries";
    static readonly Dictionary<string, (PaneView Pane, List<FileEntry> Entries)> Drags = new();

    async void OnPointerMoved(object? sender, PointerEventArgs e)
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
    }

    void OnDrop(object? sender, DragEventArgs e)
    {
        if (DropTarget(e) is not var (to, folder)) return;
        if (e.Data.Get(DragFormat) is string key && Drags.TryGetValue(key, out var drag))
        {
            if (drag.Pane == this && folder == CurrentPath) return;  // dropped where it came from
            var mode = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? TransferMode.Move : TransferMode.Copy;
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
