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
public sealed class MainWindow : Window, IPaneHost, ISidebarHost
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

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var first = new PaneView(this, Location.ThisPC, home);
        var second = new PaneView(this, Location.ThisPC, home);
        _area = new PaneArea(PaneLayout.FromPreset(LayoutPreset.SideBySide, [first.Id, second.Id]));
        _area.Add(first);
        _area.Add(second);
        _area.Rebuild();
        _active = first;
        first.SetActive(true);

        _sidebar = new Sidebar(this);
        var transfers = new TransfersPanel(app.Transfers);
        app.Transfers.Finished += item => ReloadPanesShowing(item);
        app.Connections.Changed += OnConnectionsChanged;

        _root = new Grid { ColumnDefinitions = [_sidebarColumn, new ColumnDefinition(4, GridUnitType.Pixel), new ColumnDefinition(1, GridUnitType.Star)] };
        var splitter = new GridSplitter { ResizeDirection = GridResizeDirection.Columns, Background = Brushes.Transparent };
        Grid.SetColumn(splitter, 1);
        Grid.SetColumn(_area, 2);
        _area.Margin = new Thickness(0, 4, 4, 0);
        _root.Children.Add(_sidebar);
        _root.Children.Add(splitter);
        _root.Children.Add(_area);

        var dock = new DockPanel();
        var menu = BuildMenu();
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
        Content = dock;

        Opened += (_, _) => first.FocusList();
        // Drives mapped or dropped elsewhere (Explorer, net use, a VPN going away) show up when you come back.
        Activated += (_, _) => _sidebar.RefreshShares();
        AddHandler(KeyDownEvent, OnWindowKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);
    }

    public AppServices App { get; }
    public PaneView ActivePane => _active;
    public PaneArea Area => _area;

    // Menu

    Menu BuildMenu()
    {
        MenuItem Item(string header, Action? action, string? gesture = null)
        {
            var m = new MenuItem { Header = header };
            if (gesture != null) m.InputGesture = KeyGesture.Parse(gesture);
            if (action != null) m.Click += (_, _) => action(); else m.IsEnabled = false;
            return m;
        }
        MenuItem Top(string header, params Control[] items) => new() { Header = header, ItemsSource = items };
        Separator Sep() => new();

        var layouts = Enum.GetValues<LayoutPreset>().Select(p => (Control)Item(PaneLayout.Title(p), () => ApplyPreset(p))).ToArray();
        return new Menu
        {
            ItemsSource = new Control[]
            {
                Top("_File",
                    Item("Connect to Server…", () => _ = ConnectDialogAsync(), "Ctrl+K"),
                    Item("Add Server…", () => EditServer(null)),
                    Item("Map Network Drive…", () => _ = MapShareAsync()),
                    Sep(),
                    Item("New Tab", () => _active.NewTab(), "Ctrl+T"),
                    Item("Close Tab or Pane", CloseTabOrPane, "Ctrl+W"),
                    Sep(),
                    Item("New Folder…", () => _ = _active.NewFolderAsync(), "F7"),
                    Item("Copy to Other Pane", () => _ = _active.CopyToOtherPaneAsync(TransferMode.Copy), "F5"),
                    Item("Move to Other Pane", () => _ = _active.CopyToOtherPaneAsync(TransferMode.Move), "F6"),
                    Item("Delete…", () => _ = _active.DeleteAsync(), "Delete"),
                    Item("Copy Path", () => _ = _active.CopyPathAsync(), "Ctrl+Shift+C"),
                    Item("Sync Folders…", () => ShowSync(_active), "Ctrl+Alt+Y"),
                    Item("Open in Terminal", () => _active.OpenTerminal(), "Ctrl+Alt+T"),
                    Sep(),
                    Item("Export Servers…", () => _ = ExportAsync()),
                    Item("Import Servers…", () => _ = ImportAsync()),
                    Sep(),
                    Item("Settings…", () => _ = new SettingsWindow(App).ShowAsync<object>(this), "Ctrl+OemComma"),
                    Sep(),
                    Item("Exit", Close, "Alt+F4")),
                Top("_View",
                    Item("Show Hidden Files", ToggleHidden, "Ctrl+H"),
                    Item("Reload", () => _ = _active.ReloadAsync(), "Ctrl+R"),
                    Item("Show Activity", () => new ActivityWindow(App).Show(this), "Ctrl+Alt+A"),
                    Item("Toggle Sidebar", ToggleSidebar, "Ctrl+Alt+S"),
                    Sep(),
                    Top("Layout", layouts),
                    Item("New Pane on the Right", () => Split(_active, Edge.Right), "Ctrl+OemPipe"),
                    Item("New Pane Below", () => Split(_active, Edge.Bottom), "Ctrl+Shift+OemPipe"),
                    Item("Close Pane", () => ClosePane(_active)),
                    Sep(),
                    Item("Pane on the Left", () => FocusNeighbour(-1, Axis.Row), "Ctrl+Alt+Left"),
                    Item("Pane on the Right", () => FocusNeighbour(1, Axis.Row), "Ctrl+Alt+Right"),
                    Item("Pane Above", () => FocusNeighbour(-1, Axis.Column), "Ctrl+Alt+Up"),
                    Item("Pane Below", () => FocusNeighbour(1, Axis.Column), "Ctrl+Alt+Down"),
                    Sep(),
                    Item("Next Tab", () => _active.SwitchTab(1), "Ctrl+Tab"),
                    Item("Previous Tab", () => _active.SwitchTab(-1), "Ctrl+Shift+Tab")),
                Top("_Go",
                    Item("Back", () => _ = _active.GoBackAsync(), "Alt+Left"),
                    Item("Forward", () => _ = _active.GoForwardAsync(), "Alt+Right"),
                    Item("Enclosing Folder", () => _ = _active.GoUpAsync(), "Alt+Up"),
                    Sep(),
                    Item("Go to Path…", () => _active.EditPath(), "Ctrl+L"),
                    Item("Find…", () => _active.StartFind(), "Ctrl+F"),
                    Item("Home", () => _ = OpenLocalAsync(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))),
                    Item("This PC", () => _ = OpenLocalAsync(LocalOps.Root)),
                    Sep(),
                    Item("Add to Favorite Folders", () => _ = _active.ToggleBookmarkAsync(), "Ctrl+D")),
                Top("_Help",
                    Item("Keyboard Shortcuts", () => _ = ShortcutsAsync(), "F1"),
                    Item("About Shellpane", () => _ = AboutAsync())),
            },
        };
    }

    /// <summary>Window-wide shortcuts. Pane keys (F2–F8, Space…) are handled by the pane's list.</summary>
    void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        Action? action = (e.Key, ctrl, shift, alt) switch
        {
            (Key.K, true, false, false) => () => _ = ConnectDialogAsync(),
            (Key.F, true, false, false) => () => _active.StartFind(),
            (Key.T, true, false, false) => () => _active.NewTab(),
            (Key.W, true, false, false) => CloseTabOrPane,
            (Key.H, true, false, false) => ToggleHidden,
            (Key.D, true, false, false) => () => _ = _active.ToggleBookmarkAsync(),
            (Key.OemPipe or Key.OemBackslash, true, false, false) => () => Split(_active, Edge.Right),
            (Key.OemPipe or Key.OemBackslash, true, true, false) => () => Split(_active, Edge.Bottom),
            (Key.Tab, true, false, false) => () => _active.SwitchTab(1),
            (Key.Tab, true, true, false) => () => _active.SwitchTab(-1),
            (Key.Y, true, false, true) => () => ShowSync(_active),
            (Key.T, true, false, true) => () => _active.OpenTerminal(),
            (Key.A, true, false, true) => () => new ActivityWindow(App).Show(this),
            (Key.S, true, false, true) => ToggleSidebar,
            (Key.Left, true, false, true) => () => FocusNeighbour(-1, Axis.Row),
            (Key.Right, true, false, true) => () => FocusNeighbour(1, Axis.Row),
            (Key.Up, true, false, true) => () => FocusNeighbour(-1, Axis.Column),
            (Key.Down, true, false, true) => () => FocusNeighbour(1, Axis.Column),
            (Key.OemComma, true, false, false) => () => _ = new SettingsWindow(App).ShowAsync<object>(this),
            (Key.F1, false, false, false) => () => _ = ShortcutsAsync(),
            (Key.D1 or Key.D2 or Key.D3 or Key.D4 or Key.D5 or Key.D6, false, false, true) => () => FocusPaneNumber(e.Key - Key.D1),
            _ => null,
        };
        if (action == null) return;
        // Typing in a text box keeps its own Ctrl+keys (except the ones that move between panes and tabs).
        if (e.Source is TextBox && e.Key is Key.H or Key.D or Key.W or Key.T && !alt) return;
        action();
        e.Handled = true;
    }

    // Panes

    public void PaneActivated(PaneView pane)
    {
        if (pane == _active) return;
        _previous = _active;
        _active.SetActive(false);
        _active = pane;
        pane.SetActive(true);
    }

    public PaneView? OtherPane(PaneView from)
    {
        if (_previous != null && _previous != from && _area.Panes.ContainsKey(_previous.Id)) return _previous;
        var ordered = _area.Ordered.ToList();
        if (ordered.Count < 2) return null;
        var i = ordered.IndexOf(from);
        return ordered[(i + 1) % ordered.Count];
    }

    public void Split(PaneView pane, Edge edge)
    {
        if (_area.Layout.PaneIds.Count >= PaneLayout.MaxPanes)
        {
            _ = Dialogs.Dialogs.InformAsync("Six panes is the most", "Close a pane to open another.");
            return;
        }
        var fresh = new PaneView(this, pane.Location, pane.CurrentPath);
        _area.Add(fresh);
        _area.SetLayout(_area.Layout.Inserting(fresh.Id, pane.Id, edge));
        PaneActivated(fresh);
        fresh.FocusList();
    }

    public void ClosePane(PaneView pane)
    {
        if (_area.Layout.Removing(pane.Id) is not PaneLayout rest)
        {
            return;  // the last pane stays
        }
        _area.Remove(pane.Id);
        _area.SetLayout(rest);
        if (_previous == pane) _previous = null;
        if (_active == pane)
        {
            var next = _previous ?? _area.Ordered.First();
            _active = next;
            next.SetActive(true);
            _previous = null;
            next.FocusList();
        }
    }

    void CloseTabOrPane()
    {
        if (!_active.CloseTab()) ClosePane(_active);
    }

    void ApplyPreset(LayoutPreset preset)
    {
        var existing = _area.Ordered.ToList();
        var count = PaneLayout.PaneCount(preset);
        while (existing.Count < count)
        {
            var p = new PaneView(this, _active.Location, _active.CurrentPath);
            _area.Add(p);
            existing.Add(p);
        }
        foreach (var extra in existing.Skip(count)) _area.Remove(extra.Id);
        var kept = existing.Take(count).ToList();
        _area.SetLayout(PaneLayout.FromPreset(preset, kept.Select(p => p.Id).ToList()));
        if (!kept.Contains(_active)) { _active = kept[0]; _active.SetActive(true); }
        if (_previous != null && !kept.Contains(_previous)) _previous = null;
    }

    void FocusNeighbour(int step, Axis axis)
    {
        // Reading order is good enough for rows; for columns, jump by the number of panes in a row.
        var ordered = _area.Ordered.ToList();
        var i = ordered.IndexOf(_active);
        var rowLength = _area.Layout is PaneLayout.Split { Axis: Axis.Column } s && s.Children[0] is PaneLayout.Split inner ? inner.Children.Count : 1;
        var j = i + step * (axis == Axis.Row ? 1 : Math.Max(1, rowLength));
        if (j < 0 || j >= ordered.Count) return;
        PaneActivated(ordered[j]);
        ordered[j].FocusList();
    }

    void FocusPaneNumber(int n)
    {
        var ordered = _area.Ordered.ToList();
        if (n < 0 || n >= ordered.Count) return;
        PaneActivated(ordered[n]);
        ordered[n].FocusList();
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
        foreach (var p in _area.Panes.Values) _ = p.ReloadAsync();
    }

    void OnConnectionsChanged()
    {
        // A pane on a session that closed shows the Reconnect banner on its next look.
        foreach (var p in _area.Panes.Values)
            if (p.Location is Location.Remote r && !r.Session.IsAlive) _ = p.ReloadAsync();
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
            _sidebar.Refresh();
        }
        await OpenLocalAsync(share.Root, newTab);
    }

    public async Task MapShareAsync(string? path = null, string? letter = null)
    {
        var dialog = new ShareDialog(App, path, letter);
        await dialog.ShowAsync<object>(this);
        _sidebar.Refresh();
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
        _sidebar.Refresh();
    }

    static bool IsUnder(string path, NetworkShare share)
    {
        bool Starts(string root) => path.StartsWith(root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        return (share.DriveLetter != null && Starts(share.DriveLetter)) || Starts(share.RemotePath);
    }

    public void EditServer(Favorite? favorite, string? alias = null) => _ = EditServerAsync(favorite, alias);

    async Task EditServerAsync(Favorite? favorite, string? alias)
    {
        var form = new ServerForm(App, favorite, alias);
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
        new SyncWindow(App, left, s.LeftPath, right, s.RightPath, s).Show(this);
    }

    public void ShowSync(PaneView pane)
    {
        var other = OtherPane(pane);
        new SyncWindow(App, pane.Location, pane.CurrentPath, other?.Location ?? pane.Location, other?.CurrentPath ?? pane.CurrentPath, null).Show(this);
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
        Enter  open · Backspace or ←  enclosing folder · →  open folder
        Alt+← / Alt+→  back / forward · Ctrl+L  type a path · /  filter
        Space or Insert  mark and move down · Esc  clear marks
        F2  rename · F3  view · F4  edit (saves back to the server)
        F5  copy to other pane · F6  move · F7  new folder · F8 or Delete  delete
        Ctrl+C / Ctrl+V  copy and paste files · Ctrl+Shift+C  copy path
        Ctrl+K  connect · Ctrl+T  new tab · Ctrl+W  close tab or pane
        Ctrl+\  pane on the right · Ctrl+Shift+\  pane below · Alt+1…6  go to pane
        Ctrl+H  hidden files · Ctrl+D  favorite folder · Ctrl+R  reload
        Ctrl+F  find in this folder and below (Esc goes back)
        Right-click a tab, or ★ on the tab bar, for favorite folders
        Ctrl+Alt+Y  sync folders · Ctrl+Alt+T  terminal here · Ctrl+Alt+A  activity
        Drag files between panes to copy (hold Shift to move), or in from Explorer.
        """);

    static Task AboutAsync() => Dialogs.Dialogs.InformAsync("Shellpane for Windows",
        $"Version {typeof(MainWindow).Assembly.GetName().Version?.ToString(3)}. A file manager for people who live in SSH. " +
        $"It runs Windows' own OpenSSH ({SshCommand.Executable}), so your ~/.ssh/config, keys and agent work as they do in a terminal. " +
        "Free and open source (MIT). No analytics: the only connections it makes are the SSH connections you open.");
}
