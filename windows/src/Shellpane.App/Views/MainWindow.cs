using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Shellpane.App.Dialogs;
using Shellpane.App.Services;
using Shellpane.App.Theme;
using Shellpane.Core;
using Shellpane.Core.Shares;
using Shellpane.Core.Ssh;
using Shellpane.Core.Storage;
using Shellpane.Core.Transfer;

namespace Shellpane.App.Views;

/// <summary>The window: menus, sidebar, up to six panes, transfers along the bottom.</summary>
public sealed partial class MainWindow : Window, IPaneHost, ISidebarHost
{
    readonly PaneArea _area;
    readonly Sidebar _sidebar;
    readonly Grid _root;
    PaneView _active;
    PaneView? _previous;
    readonly ColumnDefinition _sidebarColumn = new(new GridLength(240)) { MinWidth = 160, MaxWidth = 480 };

    public MainWindow(AppServices app)
    {
        App = app;
        Title = "Shellpane";
        Width = 1280;
        Height = 800;
        MinWidth = 720;
        MinHeight = 420;
        Icon = DialogWindow.MainIcon;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Dialogs.Dialogs.Owner = this;
        this.Res(BackgroundProperty, "SpBg");

        // The panes from last time; the first time, two on the home folder.
        PaneView first;
        if (PaneMemory.Restore(this) is var (layout, panes, active))
        {
            _area = new PaneArea(layout);
            foreach (var p in panes) _area.Add(p);
            first = active;
        }
        else
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            first = new PaneView(this, Location.ThisPC, home);
            var second = new PaneView(this, Location.ThisPC, home);
            _area = new PaneArea(PaneLayout.FromPreset(LayoutPreset.SideBySide, [first.Id, second.Id]));
            _area.Add(first);
            _area.Add(second);
        }
        _area.Rebuild();
        _active = first;
        first.SetActive(true);
        StartRemembering();

        _sidebar = new Sidebar(this);
        var transfers = new TransfersPanel(app.Transfers);
        app.Transfers.Finished += item => ReloadPanesShowing(item);
        app.Editing.Said += text => _active.Say(text);
        app.Editing.Uploaded += (session, folder) =>
        {
            foreach (var p in _area.Panes.Values)
                if (p.Location is Location.Remote r && r.Session.Key == session.Key && p.CurrentPath == folder) _ = p.ReloadAsync();
        };
        app.Connections.Changed += OnConnectionsChanged;

        _root = new Grid { ColumnDefinitions = [_sidebarColumn, new ColumnDefinition(4, GridUnitType.Pixel), new ColumnDefinition(1, GridUnitType.Star)] };
        var splitter = new GridSplitter { ResizeDirection = GridResizeDirection.Columns, Background = Brushes.Transparent };
        Grid.SetColumn(splitter, 1);
        Grid.SetColumn(_area, 2);
        _area.Margin = new Thickness(0, 4, 4, 0);
        _root.Children.Add(_sidebar);
        _root.Children.Add(splitter);
        _root.Children.Add(_area);
        if (app.Settings.Get("inspector", false)) ToggleInspector();

        var dock = new DockPanel();
        var menu = BuildCommandBar();
        DockPanel.SetDock(menu, Dock.Top);
        DockPanel.SetDock(transfers, Dock.Bottom);
        dock.Children.Add(menu);
        if (app.StorageProblem != null)
        {
            var warning = new Border { Padding = new Thickness(12, 6), Child = new TextBlock { Text = $"Shellpane couldn't open its database, so saved servers won't be kept this time: {app.StorageProblem}", TextWrapping = TextWrapping.Wrap } };
            warning.Res(Border.BackgroundProperty, "SpWarningBg");
            DockPanel.SetDock(warning, Dock.Top);
            dock.Children.Add(warning);
        }
        dock.Children.Add(transfers);
        dock.Children.Add(_root);
        var everything = new Grid();
        everything.Children.Add(dock);
        everything.Children.Add(_layer);
        Content = everything;

        Opened += (_, _) => first.FocusList();
        // Drives mapped or dropped elsewhere (Explorer, net use, a VPN going away) show up when you come back.
        var opening = true;
        Activated += (_, _) =>
        {
            if (!opening) _sidebar.RefreshShares();  // the sidebar has only just asked
            opening = false;
        };
        AddHandler(KeyDownEvent, OnWindowKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, OnMouseBackForward, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    /// <summary>
    /// The mouse's back and forward buttons (the side buttons on most mice), as in Explorer: they go back or forward in
    /// the pane under the pointer, or the active pane when the pointer is elsewhere (the sidebar, the command bar).
    /// </summary>
    void OnMouseBackForward(object? sender, PointerPressedEventArgs e)
    {
        if (_picker != null) return;
        var kind = e.GetCurrentPoint(this).Properties.PointerUpdateKind;
        if (kind is not (PointerUpdateKind.XButton1Pressed or PointerUpdateKind.XButton2Pressed)) return;
        var pane = e.Source is Visual v
            ? Avalonia.VisualTree.VisualExtensions.FindAncestorOfType<PaneView>(v, includeSelf: true) ?? _active
            : _active;
        if (KeyTrace.Enabled) KeyTrace.Log($"mouse {kind} over {e.Source?.GetType().Name}");
        PaneActivated(pane);
        _ = kind == PointerUpdateKind.XButton1Pressed ? pane.GoBackAsync() : pane.GoForwardAsync();
        e.Handled = true;
    }

    public AppServices App { get; }
    public PaneView ActivePane => _active;
    public PaneArea Area => _area;

    // Menu

    /// <summary>
    /// File Explorer's command bar: New, then cut, copy, paste, rename and delete as icons, Sort and View, then Shellpane's own
    /// (Connect, Sync), and "See more" (⋯) for the rest.
    /// </summary>
    Control BuildCommandBar()
    {
        MenuItem Item(string header, Action? action, string? gesture = null, string? icon = null)
        {
            var m = new MenuItem { Header = header, IsEnabled = action != null };
            if (gesture != null) m.InputGesture = KeyGesture.Parse(gesture);
            if (icon != null) m.Icon = Icons.Make(icon, 14);
            if (action != null) m.Click += (_, _) => action();
            return m;
        }
        MenuItem Check(string header, bool on, Action action, string? gesture = null)
        {
            var m = Item(header, action, gesture);
            m.ToggleType = MenuItemToggleType.CheckBox;
            m.IsChecked = on;
            return m;
        }
        MenuItem Choose(string header, bool on, Action action, string gesture)
        {
            var m = Check(header, on, action, gesture);
            m.ToggleType = MenuItemToggleType.Radio;
            return m;
        }
        Button Labeled(string icon, string label, string tip, Func<ContextMenu>? menu = null, Action? click = null)
        {
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            content.Children.Add(Icons.Make(icon, 15, "SpAccentText"));
            content.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, FontSize = 13 });
            if (menu != null) content.Children.Add(Icons.Make(Icons.ChevronDown, 10));
            var b = new Button { Content = content, Padding = new Thickness(10, 6), Focusable = false, VerticalAlignment = VerticalAlignment.Center };
            b.Classes.Add("flat");
            ToolTip.SetTip(b, tip);
            b.Click += (_, _) =>
            {
                if (click != null) { click(); return; }
                var m = menu!();
                m.Placement = Avalonia.Controls.PlacementMode.BottomEdgeAlignedLeft;
                m.Open(b);
            };
            return b;
        }
        Button Plain(string icon, string tip, Action click)
        {
            var b = Icons.Button(icon, tip, click, 16);
            b.Padding = new Thickness(10, 7);
            return b;
        }
        Control Divider() => new Border { Width = 1, Margin = new Thickness(6, 8), VerticalAlignment = VerticalAlignment.Stretch }.Res(Border.BackgroundProperty, "SpBorder");

        var commander = App.CommanderKeys;
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6, 2) };
        bar.Children.Add(Labeled(Icons.Plus, "New", "Create a folder, a tab, a pane or a connection", () => new ContextMenu
        {
            ItemsSource = new Control[]
            {
                Item("Folder", () => _ = _active.NewFolderAsync(), "Ctrl+Shift+N", Icons.NewFolder),
                Item("Tab", () => _active.NewTab(), "Ctrl+T", Icons.Plus),
                Item("Pane on the right", () => Split(_active, Edge.Right), null, Icons.Split),
                Item("Pane below", () => Split(_active, Edge.Bottom)),
                new Separator(),
                Item("Server…", () => EditServer(null), null, Icons.Server),
                Item("Connection…", () => _ = ConnectDialogAsync(), "Ctrl+K", Icons.Connect),
                Item("Network drive…", () => _ = MapShareAsync(), null, Icons.Share),
            },
        }));
        bar.Children.Add(Divider());
        bar.Children.Add(Plain(Icons.Cut, "Cut (Ctrl+X)", () => _ = _active.CopyToClipboardAsync(cut: true)));
        bar.Children.Add(Plain(Icons.Copy, "Copy (Ctrl+C)", () => _ = _active.CopyToClipboardAsync(cut: false)));
        bar.Children.Add(Plain(Icons.Paste, "Paste (Ctrl+V)", () => _ = _active.PasteFromBarAsync()));
        bar.Children.Add(Plain(Icons.Rename, "Rename (F2)", () => _active.BeginRename()));
        bar.Children.Add(Plain(Icons.Delete, "Delete (Delete)", () => _ = _active.DeleteAsync()));
        bar.Children.Add(Divider());
        bar.Children.Add(Labeled(Icons.Transfer, "Copy to", "Copy the selection to another pane or tab: pick which one" + (commander ? " (F5)" : ""),
                                 click: () => _ = _active.CopyToOtherPaneAsync(TransferMode.Copy, ask: true)));
        bar.Children.Add(Labeled(Icons.Forward, "Move to", "Move the selection to another pane or tab: pick which one" + (commander ? " (F6)" : ""),
                                 click: () => _ = _active.CopyToOtherPaneAsync(TransferMode.Move, ask: true)));
        bar.Children.Add(Divider());
        bar.Children.Add(Labeled(Icons.Sort, "Sort", "Sort by", () => new ContextMenu
        {
            ItemsSource = new Control[]
            {
                Item("Name", () => _active.SortBy("Name", false)),
                Item("Date modified", () => _active.SortBy("Date modified", true)),
                Item("Type", () => _active.SortBy("Type", false)),
                Item("Size", () => _active.SortBy("Size", true)),
                new Separator(),
                Item("Ascending", () => _active.SortDirection(false)),
                Item("Descending", () => _active.SortDirection(true)),
            },
        }));
        bar.Children.Add(Labeled(Icons.View, "View", "Show or hide things, arrange panes", () => new ContextMenu
        {
            ItemsSource = new Control[]
            {
                Choose("List", _active.View == ViewMode.List, () => _active.SetView(ViewMode.List), "Ctrl+D1"),
                Choose("Icons", _active.View == ViewMode.Icons, () => _active.SetView(ViewMode.Icons), "Ctrl+D2"),
                Choose("Columns", _active.View == ViewMode.Columns, () => _active.SetView(ViewMode.Columns), "Ctrl+D3"),
                new Separator(),
                Item("Larger", () => _active.ZoomBy(1), "Ctrl+OemPlus"),
                Item("Smaller", () => _active.ZoomBy(-1), "Ctrl+OemMinus"),
                Item("Normal size", () => _active.ZoomBy(0), "Ctrl+D0"),
                new Separator(),
                Check("Hidden items", App.ShowHidden, ToggleHidden, "Ctrl+H"),
                Check("Navigation pane", _sidebarColumn.Width.Value >= 1, ToggleSidebar),
                Check("Details and log", _inspector != null, ToggleInspector, "Ctrl+Alt+I"),
                Item("Quick Look", () => _active.ToggleQuickLook(), commander ? "F3" : "Space"),
                Item("Filter this folder…", () => _active.ShowFilterBox()),
                new Separator(),
                new MenuItem { Header = "Layout", Icon = Icons.Make(Icons.Split, 14), ItemsSource = Enum.GetValues<LayoutPreset>().Select(p => (Control)Item(PaneLayout.Title(p), () => ApplyPreset(p))).ToArray() },
                Item("Close pane", () => ClosePane(_active)),
            },
        }));
        bar.Children.Add(Labeled(Icons.StarFilled, "Favorites", "Your favorite folders, and adding this one (Ctrl+D)", () => _active.FavoritesMenu()));
        bar.Children.Add(Divider());
        bar.Children.Add(Labeled(Icons.Connect, "Connect", "Connect to a server (Ctrl+K)", click: () => _ = ConnectDialogAsync()));
        bar.Children.Add(Labeled(Icons.Sync, "Sync", "Compare and sync two folders (Ctrl+Alt+Y)", click: () => ShowSync(_active)));
        var more = Plain(Icons.More, "See more", () => { });
        more.Click += (_, _) =>
        {
            var m = new ContextMenu
            {
                Placement = Avalonia.Controls.PlacementMode.BottomEdgeAlignedLeft,
                ItemsSource = new Control[]
                {
                    Item("Open in Terminal", () => _active.OpenTerminal(), "Ctrl+Alt+T", Icons.Terminal),
                    Item("Copy as path", () => _ = _active.CopyPathAsync(), "Ctrl+Shift+C"),
                    Item("Properties", () => _active.ShowProperties(), "Alt+Enter", Icons.Properties),
                    new Separator(),
                    Item("Map network drive…", () => _ = MapShareAsync(), null, Icons.Share),
                    Item("Add server…", () => EditServer(null), null, Icons.Server),
                    Item("Export servers…", () => _ = ExportAsync()),
                    Item("Import servers…", () => _ = ImportAsync()),
                    Item("Activity", () => new ActivityWindow(App).Show(this), "Ctrl+Alt+A"),
                    new Separator(),
                    Item("Options", () => _ = new SettingsWindow(App).ShowAsync<object>(this), null, Icons.Settings),
                    Item("Keyboard shortcuts", () => _ = ShortcutsAsync(), "F1"),
                    Item("About Shellpane", () => _ = AboutAsync()),
                },
            };
            m.Open(more);
        };
        bar.Children.Add(more);
        var border = new Border { Child = bar, BorderThickness = new Thickness(0, 0, 0, 1) };
        border.Res(Border.BorderBrushProperty, "SpBorder");
        border.Res(Border.BackgroundProperty, "SpSurface");
        return border;
    }

    /// <summary>Window-wide shortcuts. Pane keys (F2–F8, Space…) are handled by the pane's list.</summary>
    void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        if (KeyTrace.Enabled) KeyTrace.Log($"key {e.Key} ({e.KeyModifiers}) from {e.Source?.GetType().Name}, focus on {FocusManager?.GetFocusedElement()?.GetType().Name ?? "nothing"}");
        if (_picker != null) { _picker.Key(e); return; }
        if (_mover != null) { if (e.Key == Key.Escape) _mover.End(null); e.Handled = true; return; }
        Action? action = (e.Key, ctrl, shift, alt) switch
        {
            (Key.D1, true, false, false) => () => _active.SetView(ViewMode.List),
            (Key.D2, true, false, false) => () => _active.SetView(ViewMode.Icons),
            (Key.D3, true, false, false) => () => _active.SetView(ViewMode.Columns),
            (Key.OemPlus or Key.Add, true, _, false) => () => _active.ZoomBy(1),
            (Key.OemMinus or Key.Subtract, true, _, false) => () => _active.ZoomBy(-1),
            (Key.D0 or Key.NumPad0, true, false, false) => () => _active.ZoomBy(0),
            (Key.K, true, false, false) => () => _ = ConnectDialogAsync(),
            // Back and forward from anywhere in the window, as in Explorer (and the keys some mice and keyboards send).
            (Key.Left, false, false, true) => () => _ = _active.GoBackAsync(),
            (Key.Right, false, false, true) => () => _ = _active.GoForwardAsync(),
            (Key.BrowserBack, _, _, _) => () => _ = _active.GoBackAsync(),
            (Key.BrowserForward, _, _, _) => () => _ = _active.GoForwardAsync(),
            (Key.F, true, false, false) => () => _active.StartFind(),
            (Key.T, true, false, false) => () => _active.NewTab(),
            (Key.W, true, false, false) => CloseTabOrPane,
            (Key.H, true, false, false) => ToggleHidden,
            (Key.N, true, true, false) => () => _ = _active.NewFolderAsync(),
            (Key.E, true, false, false) => () => _active.StartFind(),
            (Key.Enter, false, false, true) => () => _active.ShowProperties(),
            (Key.F3, false, false, false) when !App.CommanderKeys => () => _active.StartFind(),
            (Key.D, true, false, false) => () => _ = _active.ToggleBookmarkAsync(),
            (Key.OemPipe or Key.OemBackslash, true, false, false) => () => Split(_active, Edge.Right),
            (Key.OemPipe or Key.OemBackslash, true, true, false) => () => Split(_active, Edge.Bottom),
            (Key.Tab, true, false, false) => () => _active.SwitchTab(1),
            (Key.Tab, true, true, false) => () => _active.SwitchTab(-1),
            (Key.Y, true, false, true) => () => ShowSync(_active),
            (Key.T, true, false, true) => () => _active.OpenTerminal(),
            (Key.A, true, false, true) => () => new ActivityWindow(App).Show(this),
            (Key.S, true, false, true) => ToggleSidebar,
            (Key.I, true, false, true) => ToggleInspector,
            (Key.Left, true, false, true) => () => FocusNeighbour(Edge.Left),
            (Key.Right, true, false, true) => () => FocusNeighbour(Edge.Right),
            (Key.Up, true, false, true) => () => FocusNeighbour(Edge.Top),
            (Key.Down, true, false, true) => () => FocusNeighbour(Edge.Bottom),
            (Key.OemComma, true, false, false) => () => _ = new SettingsWindow(App).ShowAsync<object>(this),
            (Key.F1, false, false, false) => () => _ = ShortcutsAsync(),
            (Key.D1 or Key.D2 or Key.D3 or Key.D4 or Key.D5 or Key.D6, false, false, true) => () => FocusPaneNumber(e.Key - Key.D1),
            _ => null,
        };
        if (action == null) return;
        // Typing in a text box keeps its own Ctrl+keys (except the ones that move between panes and tabs).
        if (e.Source is TextBox && (e.Key is Key.H or Key.D or Key.W or Key.T or Key.N or Key.E or Key.Enter or Key.F3) && !(alt && e.Key != Key.Enter)) return;
        action();
        e.Handled = true;
    }

    /// <summary>The active pane is another one, or it shows something else.</summary>
    void ActiveChanged() => _inspector?.Show(_active);

    public void SelectionChanged(PaneView pane)
    {
        if (pane == _active) _inspector?.Show(pane);
    }

    Inspector? _inspector;
    GridSplitter? _inspectorEdge;

    /// <summary>The panel at the right with the selection's details and the log.</summary>
    internal Inspector? InspectorPanel => _inspector;

    void ToggleInspector()
    {
        if (_inspector != null)
        {
            _root.Children.Remove(_inspector);
            _root.Children.Remove(_inspectorEdge!);
            _root.ColumnDefinitions.RemoveRange(_root.ColumnDefinitions.Count - 2, 2);
            _inspector = null;
            App.Settings.Set("inspector", false);
            return;
        }
        _inspector = new Inspector(App, _active, ToggleInspector);
        _inspectorEdge = new GridSplitter { ResizeDirection = GridResizeDirection.Columns, Background = Brushes.Transparent };
        _root.ColumnDefinitions.Add(new ColumnDefinition(4, GridUnitType.Pixel));
        _root.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(270)) { MinWidth = 220, MaxWidth = 460 });
        Grid.SetColumn(_inspectorEdge, _root.ColumnDefinitions.Count - 2);
        Grid.SetColumn(_inspector, _root.ColumnDefinitions.Count - 1);
        _root.Children.Add(_inspectorEdge);
        _root.Children.Add(_inspector);
        App.Settings.Set("inspector", true);
    }

    void ToggleHidden()
    {
        App.ShowHidden = !App.ShowHidden;
        foreach (var p in _area.Panes.Values) p.RefreshHidden();
    }

    void ToggleSidebar()
    {
        var show = _sidebarColumn.Width.Value < 1;
        _sidebarColumn.MinWidth = show ? 160 : 0;
        _sidebarColumn.Width = new GridLength(show ? 240 : 0);
    }

    void ReloadPanesShowing(TransferItem item)
    {
        // Only the panes looking at the side that changed: a finished upload doesn't make this PC's panes read their folders again.
        foreach (var p in _area.Panes.Values)
            if (item.Changed(p.Location)) _ = p.ReloadAsync();
    }

    void OnConnectionsChanged()
    {
        // A pane on a session that closed shows the Reconnect banner on its next look.
        foreach (var p in _area.Panes.Values)
            if (p.Location is Location.Remote { Session: { IsAlive: false, IsRemembered: false } }) _ = p.ReloadAsync();
    }

    // Opening places (sidebar)

    async Task<PaneView> Target(bool newTab, Location location, string path)
    {
        if (newTab) { _active.NewTab(location, path); return _active; }
        await _active.NavigateAsync(location, path);
        return _active;
    }

    public async Task OpenLocalAsync(string path, bool newTab = false)
    {
        var pane = await Target(newTab, Location.ThisPC, path);
        pane.FocusList();
    }

    async Task<RemoteSession?> ConnectWithFeedback(string label, Func<Task<RemoteSession>> connect)
    {
        var pane = _active;
        pane.ShowConnecting(label);
        try
        {
            return await connect();
        }
        catch (Exception e)
        {
            pane.ClearConnecting();
            await ConnectionManager.ShowFailureAsync(label, e);
            return null;
        }
        finally
        {
            pane.ClearConnecting();
        }
    }

    public async Task OpenFavoriteAsync(Favorite favorite, string? path = null, bool newTab = false)
    {
        var session = await ConnectWithFeedback(favorite.Name, () => App.Connections.ConnectAsync(favorite));
        if (session == null) return;
        var start = path ?? (favorite.InitialPath is { Length: > 0 } p ? RemotePathResolve(p, session) : session.Home);
        var pane = await Target(newTab, new Location.Remote(session), start);
        pane.FocusList();
    }

    static string RemotePathResolve(string typed, RemoteSession s) => Shellpane.Core.Sftp.RemotePath.Resolve(typed, s.Home, s.Home);

    public async Task OpenAliasAsync(string alias, string? path = null, bool newTab = false)
    {
        var session = await ConnectWithFeedback(alias, () => App.Connections.ConnectAsync(new SshTarget(alias)));
        if (session == null) return;
        var pane = await Target(newTab, new Location.Remote(session), path ?? session.Home);
        pane.FocusList();
    }

    public Task AddActiveFolderToFavoritesAsync() => _active.AddCurrentFolderToFavoritesAsync();

    public async Task OpenBookmarkAsync(Bookmark bookmark, bool newTab = false)
    {
        switch (bookmark.Place)
        {
            case Place.Server s:
                if (App.Favorites.Get(s.FavoriteId) is Favorite f) await OpenFavoriteAsync(f, bookmark.Path, newTab);
                break;
            case Place.Alias a:
                await OpenAliasAsync(a.SshAlias, bookmark.Path, newTab);
                break;
            default:
                await OpenLocalAsync(bookmark.Path, newTab);
                break;
        }
    }

    async Task ConnectDialogAsync()
    {
        var result = await ConnectDialog.AskAsync(App);
        if (result == null) return;
        var (target, password, save) = result.Value;
        if (save)
        {
            var fav = new Favorite { Name = target.Host, Host = target.Host, Port = target.Port, Username = target.User, KeychainRef = Guid.NewGuid().ToString().ToUpperInvariant() };
            try
            {
                App.Favorites.Save(fav);
                App.NotifySavedItemsChanged();
                var s = await ConnectWithFeedback(fav.Name, () => App.Connections.ConnectAsync(fav, password));
                if (s != null) await (await Target(false, new Location.Remote(s), s.Home)).ReloadAsync();
            }
            catch (Exception e) { await Dialogs.Dialogs.InformAsync("Couldn't save the server", e.Message); }
            return;
        }
        var session = await ConnectWithFeedback(target.DisplayName, () => App.Connections.ConnectAsync(target, password));
        if (session != null) (await Target(false, new Location.Remote(session), session.Home)).FocusList();
    }

    // Network shares

    public async Task OpenShareAsync(NetworkShare share, bool newTab = false)
    {
        if (!share.IsConnected)
        {
            // A remembered drive whose server was away: connect it again, asking for a login only if Windows needs one.
            try { await Task.Run(() => App.Shares.Map(share.RemotePath, share.DriveLetter, share.IsPersistent)); }
            catch (ShareException e) when (e.NeedsCredentials)
            {
                await MapShareAsync(share.RemotePath, share.DriveLetter);  // the dialog asks for the login
                return;
            }
            catch (Exception e)
            {
                await Dialogs.Dialogs.InformAsync($"Couldn't reconnect {share.Title}", e.Message);
                return;
            }
            _sidebar.RefreshSharesAndDrives();
        }
        await OpenLocalAsync(share.Root, newTab);
    }

    public async Task MapShareAsync(string? path = null, string? letter = null)
    {
        var dialog = new ShareDialog(App, path, letter);
        await dialog.ShowAsync<object>(this);
        _sidebar.RefreshSharesAndDrives();
        if (dialog.Result is NetworkShare share) await OpenLocalAsync(share.Root);
    }

    public async Task DisconnectShareAsync(NetworkShare share)
    {
        var d = new DialogWindow(share.IsConnected ? $"Disconnect {share.Title}?" : $"Forget {share.Title}?",
            share.IsConnected ? "Files stay on the server. Panes showing it go back to This PC." : "Windows stops trying to reconnect it at sign-in.");
        var forget = new CheckBox { Content = "Don't reconnect it when I sign in", IsChecked = true, IsVisible = share.IsPersistent && share.IsConnected };
        d.AddContent(forget);
        d.AddButton("Cancel", null, isCancel: true);
        d.AddButton(share.IsConnected ? "Disconnect" : "Forget", "ok", isDefault: true);
        if (await d.ShowAsync<string>() != "ok") return;
        var name = share.DriveLetter ?? share.RemotePath;
        var keepRemembered = share.IsConnected && share.IsPersistent && forget.IsChecked != true;
        try
        {
            await Task.Run(() => App.Shares.Disconnect(name, force: false, forget: !keepRemembered));
        }
        catch (ShareException e) when (e.FilesOpen)
        {
            if (!await Dialogs.Dialogs.ConfirmAsync($"Files on {share.Title} are open", "Disconnect anyway? Apps using them may lose unsaved changes.", "Disconnect Anyway", danger: true))
                return;
            try { await Task.Run(() => App.Shares.Disconnect(name, force: true, forget: !keepRemembered)); }
            catch (Exception again) { await Dialogs.Dialogs.InformAsync($"Couldn't disconnect {share.Title}", again.Message); return; }
        }
        catch (Exception e)
        {
            await Dialogs.Dialogs.InformAsync($"Couldn't disconnect {share.Title}", e.Message);
            return;
        }
        App.Log.Record(LogOperation.Disconnect, share.RemotePath, message: "Network drive " + (share.DriveLetter ?? "(no letter)"));
        foreach (var pane in _area.Panes.Values.Where(p => p.Location is Location.Local && IsUnder(p.CurrentPath, share)))
            await pane.NavigateAsync(Location.ThisPC, LocalOps.Root);
        _sidebar.RefreshSharesAndDrives();
    }

    static bool IsUnder(string path, NetworkShare share)
    {
        bool Starts(string root) => path.StartsWith(root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        return (share.DriveLetter != null && Starts(share.DriveLetter)) || Starts(share.RemotePath);
    }

    public void EditServer(Favorite? favorite, string? alias = null, string? group = null) => _ = EditServerAsync(favorite, alias, group);

    async Task EditServerAsync(Favorite? favorite, string? alias, string? group)
    {
        var form = new ServerForm(App, favorite, alias, group);
        var result = await form.ShowAsync<object>(this);
        App.NotifySavedItemsChanged();
        if (result is ServerForm.Outcome.Connect && form.Saved is Favorite saved) await OpenFavoriteAsync(saved);
    }

    public void OpenSynclet(Synclet synclet) => _ = OpenSyncletAsync(synclet);

    async Task OpenSyncletAsync(Synclet s)
    {
        async Task<Location?> Side(string? favoriteId)
        {
            if (favoriteId == null) return Location.ThisPC;
            if (App.Favorites.Get(favoriteId) is not Favorite f) return null;
            var session = await ConnectWithFeedback(f.Name, () => App.Connections.ConnectAsync(f));
            return session == null ? null : new Location.Remote(session);
        }
        var left = await Side(s.LeftFavoriteId);
        var right = await Side(s.RightFavoriteId);
        if (left == null || right == null) return;
        ShowSync(new SyncWindow(App, left, s.LeftPath, right, s.RightPath, s));
    }

    public void ShowSync(PaneView pane)
    {
        _ = ShowSyncAsync(pane);
    }

    async Task ShowSyncAsync(PaneView pane)
    {
        if (pane.IsStartPage || pane.IsThisPCRoot) { pane.Say("Open a folder here first, then compare it with another"); return; }
        var from = pane.CurrentTab;
        var request = new PickRequest
        {
            SourceNote = "Comparing this folder", Action = "Compare with this folder", Refuses = t => PaneView.WhyNot(t, from.Location, from.Path),
        };
        var place = OnlyOtherPane(pane) is { } only && request.Refuses(only.CurrentTab) == null ? new PickedPlace(only, only.CurrentTab) : await PickPlaceAsync(pane, request);
        if (place != null) ShowSync(new SyncWindow(App, from.Location, from.Path, place.Tab.Location, place.Tab.Path, null));
    }

    void ShowSync(SyncWindow window)
    {
        window.Synced += (left, right) =>
        {
            foreach (var p in _area.Panes.Values)
                if (TransferItem.IsSame(p.Location, left) || TransferItem.IsSame(p.Location, right)) _ = p.ReloadAsync();
        };
        window.Show(this);
    }

    public void ShowInfo(PaneView pane, FileRow row) => _ = new InfoDialog(App, pane, row.Entry).ShowAsync<object>(this);

    // Import and export

    async Task ExportAsync()
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export Servers",
            SuggestedFileName = "Shellpane servers.json",
            DefaultExtension = "json",
            FileTypeChoices = [new FilePickerFileType("Shellpane servers") { Patterns = ["*.json"] }],
        });
        if (file == null) return;
        try
        {
            var data = BackupIO.Export(App.Favorites, App.Groups, App.Synclets);
            await using var stream = await file.OpenWriteAsync();
            await stream.WriteAsync(data);
            await Dialogs.Dialogs.InformAsync("Servers exported", "Passwords aren't in the file: each computer asks once, then remembers.");
        }
        catch (Exception e) { await Dialogs.Dialogs.InformAsync("Couldn't export the servers", e.Message); }
    }

    async Task ImportAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import Servers",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("Shellpane servers") { Patterns = ["*.json"] }],
        });
        if (files.Count == 0) return;
        try
        {
            await using var stream = await files[0].OpenReadAsync();
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms);
            var r = BackupIO.Import(ms.ToArray(), App.Favorites, App.Groups, App.Synclets);
            App.NotifySavedItemsChanged();
            await Dialogs.Dialogs.InformAsync("Servers imported",
                $"Added {r.Servers} server{(r.Servers == 1 ? "" : "s")}, {r.Groups} group{(r.Groups == 1 ? "" : "s")} and {r.Syncs} sync{(r.Syncs == 1 ? "" : "s")}." +
                (r.Skipped > 0 ? $" {r.Skipped} were already here." : ""));
        }
        catch (Exception e) { await Dialogs.Dialogs.InformAsync("Couldn't import the servers", e.Message); }
    }

    // Help

    static Task ShortcutsAsync() => Dialogs.Dialogs.InformAsync("Keyboard shortcuts", """
        As in File Explorer:
        Enter  open · Backspace  back · Alt+← / Alt+→  back / forward · Alt+↑  up
        Space  Quick Look at a file · → / ←  open a folder in place, close it again
        F2  rename · F5  refresh · F3, Ctrl+F or Ctrl+E  search · F4, Alt+D or Ctrl+L  address bar
        Ctrl+Shift+N  new folder · Delete  to the Recycle Bin · Shift+Delete  delete for good
        Ctrl+X / Ctrl+C / Ctrl+V  cut, copy, paste (with Explorer too) · Ctrl+Shift+C  copy as path
        Alt+Enter  properties · F6  the other pane · Ctrl+A  select all

        Commander keys (Options › Keyboard): F3 Quick Look · F4 edit · F5 copy to the other pane · F6 move
        F7 new folder · F8 delete · Space or Insert mark · / filter · ← and → up and open

        Copy to and Move to (at the top): the panes and tabs that can take the files light up;
        click one, or press its number. Esc backs out.
        Ctrl+1 / Ctrl+2 / Ctrl+3  list, icons, columns · Ctrl++ / Ctrl+− / Ctrl+0  bigger, smaller, actual size
        Ctrl+K  connect · Ctrl+T  new tab · Ctrl+W  close tab or pane · middle-click a tab to close it
        Drag a tab to another pane, or to an edge to make a pane of it
        Ctrl+\  pane on the right · Ctrl+Shift+\  pane below · Alt+1…6  go to pane
        Ctrl+H  hidden files · Ctrl+D  favorite folder · Ctrl+R  reload
        Ctrl+F  find in this folder and below (Esc goes back)
        ☆ in the address bar adds this folder to Favorites; right-click a tab for favorite folders
        Ctrl+Alt+Y  sync folders · Ctrl+Alt+T  terminal here · Ctrl+Alt+A  activity
        Ctrl+Alt+I  details and log
        Drag files between panes to copy (hold Shift to move), or to and from Explorer.
        """);

    static Task AboutAsync() => Dialogs.Dialogs.InformAsync("Shellpane for Windows",
        $"Version {BuildInfo.Describe}" +
        (StartupTrace.TimeToReady is TimeSpan ready ? $" · opened in {ready.TotalSeconds:0.0} s" : "") + ". A file manager for people who live in SSH. " +
        $"It runs Windows' own OpenSSH ({SshCommand.Executable}), so your ~/.ssh/config, keys and agent work as they do in a terminal. " +
        "Free and open source (MIT). No analytics: the only connections it makes are the SSH connections you open.",
        $"How this launch went (also in {StartupTrace.LogPath}):\n{StartupTrace.Text}\n\nCrash log: {CrashGuard.LogPath}",
        "Copy Details", $"Shellpane {BuildInfo.Describe} on {Environment.OSVersion}\n{StartupTrace.Text}");
}
