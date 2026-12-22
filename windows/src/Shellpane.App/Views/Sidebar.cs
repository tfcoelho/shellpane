using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Shellpane.App.Dialogs;
using Shellpane.App.Services;
using Shellpane.App.Theme;
using Shellpane.Core.Shares;
using Shellpane.Core.Storage;
using Shellpane.Core.Transfer;

namespace Shellpane.App.Views;

/// <summary>What the sidebar asks the window to do.</summary>
public interface ISidebarHost
{
    AppServices App { get; }
    Task OpenLocalAsync(string path, bool newTab = false);
    Task OpenFavoriteAsync(Favorite favorite, string? path = null, bool newTab = false);
    Task OpenAliasAsync(string alias, string? path = null, bool newTab = false);
    Task OpenBookmarkAsync(Bookmark bookmark, bool newTab = false);
    Task AddActiveFolderToFavoritesAsync();
    void EditServer(Favorite? favorite, string? alias = null, string? group = null);
    void OpenSynclet(Synclet synclet);
    Task OpenShareAsync(NetworkShare share, bool newTab = false);
    Task MapShareAsync(string? path = null, string? letter = null);
    Task DisconnectShareAsync(NetworkShare share);
}

/// <summary>This PC, Favorite Folders, Servers (in groups), SSH config hosts and saved syncs.</summary>
public sealed class Sidebar : UserControl
{
    readonly ISidebarHost _host;
    readonly StackPanel _stack = new() { Margin = new Thickness(6, 8, 6, 12) };
    /// <summary>Where rows go: the section being filled, or the group in it.</summary>
    StackPanel _into;
    /// <summary>Sections and groups folded away, kept between launches.</summary>
    readonly HashSet<string> _folded;
    Dictionary<string, Appearance> _looks = [];

    public Sidebar(ISidebarHost host)
    {
        _host = host;
        _into = _stack;
        _folded = host.App.Settings.Get("sidebar_folded", new List<string>()).ToHashSet();
        var scroll = new ScrollViewer { Content = _stack, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        Content = scroll;
        this.Res(BackgroundProperty, "SpSurface");
        // While the app opens, Windows is already being asked: usually it has answered by now.
        var asked = Warmup.Sidebar;
        if (asked is { IsCompletedSuccessfully: true }) _facts = asked.Result;
        Refresh();
        if (asked == null) RefreshSharesAndDrives();
        else if (!asked.IsCompletedSuccessfully) Probe(asked);
        DetachedFromVisualTree += (_, _) => _closed = true;
        AttachedToVisualTree += (_, _) => _closed = false;
        host.App.SavedItemsChanged += Refresh;
        host.App.Connections.Changed += Refresh;
    }

    AppServices App => _host.App;

    public void Refresh()
    {
        _stack.Children.Clear();
        _into = _stack;
        _looks = SafeAppearances();
        StartupTrace.Time("sidebar: Home and Quick access", ThisPC);
        StartupTrace.Time("sidebar: Favorites", Bookmarks);
        StartupTrace.Time("sidebar: This PC drives", Drives);
        StartupTrace.Time("sidebar: Network", Shares);
        StartupTrace.Time("sidebar: Servers", Servers);
        StartupTrace.Time("sidebar: SSH config", ConfigHosts);
        StartupTrace.Time("sidebar: Syncs", Syncs);
    }

    // Sections

    void Header(string title, Control? accessory = null)
    {
        var text = new TextBlock { Text = title, FontSize = 12, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        text.Res(TextBlock.ForegroundProperty, "SpTextMuted");
        var dock = new DockPanel { Margin = new Thickness(8, _stack.Children.Count == 0 ? 0 : 14, 2, 4), Background = Brushes.Transparent, Cursor = new Cursor(StandardCursorType.Hand) };
        if (accessory != null) { DockPanel.SetDock(accessory, Dock.Right); dock.Children.Add(accessory); }
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        line.Children.Add(text);
        dock.Children.Add(line);
        _stack.Children.Add(dock);
        _into = Folding("section:" + title, dock, line, false);
        _stack.Children.Add(_into);
    }

    /// <summary>What a click on <paramref name="handle"/> folds away and brings back. The ▸ shows while it's folded, or under the pointer.</summary>
    StackPanel Folding(string key, Control handle, Panel line, bool always)
    {
        var body = new StackPanel { IsVisible = !_folded.Contains(key) };
        var turn = new RotateTransform(body.IsVisible ? 90 : 0);
        var arrow = Icons.Make(Icons.Chevron, 9, "SpTextMuted");
        arrow.RenderTransform = turn;
        arrow.Opacity = always || !body.IsVisible ? 1 : 0;
        line.Children.Add(arrow);
        handle.PointerEntered += (_, _) => arrow.Opacity = 1;
        handle.PointerExited += (_, _) => arrow.Opacity = always || !body.IsVisible ? 1 : 0;
        void Toggle()
        {
            body.IsVisible = !body.IsVisible;
            turn.Angle = body.IsVisible ? 90 : 0;
            if (body.IsVisible) _folded.Remove(key); else _folded.Add(key);
            try { App.Settings.Set("sidebar_folded", _folded.ToList()); } catch { }
        }
        if (handle is Button b) b.Click += (_, _) => Toggle();
        else handle.PointerPressed += (_, e) => { if (e.GetCurrentPoint(handle).Properties.IsLeftButtonPressed) Toggle(); };
        return body;
    }

    /// <summary>A place on this PC: Windows' own icon, unless you've given it another look.</summary>
    Button PlaceRow(string label, string icon, string path, Func<bool, Task> open, string? tip, Avalonia.Media.Imaging.Bitmap? image, double indent = 0)
    {
        _looks.TryGetValue(AppearanceKey.PlaceKey(path), out var look);
        return Row(label, look?.Icon is { } chosen ? Icons.ForName(chosen, icon) : icon, look?.Colour, open, tip, indent: indent, image: look?.Icon == null ? image : null,
            menu: () => Menu(("Open", () => _ = open(false)), ("Open in New Tab", () => _ = open(true)), ("-", null), ("Edit…", () => _ = EditAsync(Dialogs.LookForm.ForPlace(App, label, path)))));
    }

    static Task EditAsync(Dialogs.LookForm form) => form.ShowAsync<object>();

    /// <summary>A connection's state, as a dot: green connected, amber connecting, red when it failed or dropped.</summary>
    enum Dot { None, Connected, Connecting, Failed }

    Dot StateOf(string key, bool connected, bool connecting) => connected ? Dot.Connected : connecting ? Dot.Connecting : App.Connections.HasFailed(key) ? Dot.Failed : Dot.None;

    Button Row(string label, string icon, string? colour, Func<bool, Task>? open, string? tip = null, Dot dot = Dot.None,
               Func<ContextMenu>? menu = null, double indent = 0, string? iconKey = null, Avalonia.Media.Imaging.Bitmap? image = null)
    {
        var content = new DockPanel();
        Control glyph;
        if (image != null && (colour == null || colour == "none")) glyph = Icons.Image(image, icon, 16);  // Windows' own icon
        else
        {
            glyph = Icons.Make(icon, 15);
            if (colour != null && colour != "none") Icons.Tint(glyph, Palette.ConnectionKey(colour));
            else Icons.Tint(glyph, iconKey ?? "SpAccentText");
        }
        glyph.Margin = new Thickness(0, 0, 8, 0);
        DockPanel.SetDock(glyph, Dock.Left);
        content.Children.Add(glyph);
        if (dot != Dot.None)
        {
            var light = new Avalonia.Controls.Shapes.Ellipse { Width = 7, Height = 7, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 2, 0) };
            light.Res(Avalonia.Controls.Shapes.Shape.FillProperty, dot switch { Dot.Connected => "SpSuccess", Dot.Connecting => "SpWarning", _ => "SpDanger" });
            ToolTip.SetTip(light, dot switch { Dot.Connected => "Connected", Dot.Connecting => "Connecting…", _ => "The last connection failed or dropped. Click to connect." });
            DockPanel.SetDock(light, Dock.Right);
            content.Children.Add(light);
        }
        content.Children.Add(new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, FontSize = 13 });
        var b = new Button
        {
            Content = content,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(8 + indent, 4, 6, 4),
            Focusable = false,
        };
        // Made when it's asked for: most rows' menus are never opened.
        if (menu != null)
        {
            b.ContextRequested += (_, e) =>
            {
                menu().Open(b);
                e.Handled = true;
            };
        }
        if (tip != null) ToolTip.SetTip(b, tip);
        if (open != null)
        {
            b.Click += (_, _) => CrashGuard.Run(() => open(false), "sidebar: " + label);
            b.AddHandler(PointerReleasedEvent, (_, e) =>
            {
                if (e.InitialPressMouseButton == MouseButton.Middle) CrashGuard.Run(() => open(true), "sidebar: " + label);  // middle click: a new tab
            }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        }
        _into.Children.Add(b);
        return b;
    }

    static ContextMenu Menu(params (string Header, Action? Action)[] items)
    {
        var menu = new ContextMenu();
        var list = new List<Control>();
        foreach (var (header, action) in items)
        {
            if (header == "-") { list.Add(new Separator()); continue; }
            var m = new MenuItem { Header = header, IsEnabled = action != null };
            if (action != null) m.Click += (_, _) => action();
            list.Add(m);
        }
        menu.ItemsSource = list;
        return menu;
    }

    /// <summary>Explorer's navigation pane: Home, the usual folders (Quick access), then This PC and its drives.</summary>
    void ThisPC()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        PlaceRow("Home", Icons.Home, home, n => _host.OpenLocalAsync(home, n), home, null);
        var existing = SidebarFacts.QuickAccess().Where(q => !_facts.MissingFolders.Contains(q.Path)).ToList();
        if (existing.Count > 0)
        {
            Header("Quick access");
            foreach (var (name, path, icon) in existing)
            {
                var p = path;
                PlaceRow(name, icon, p, n => _host.OpenLocalAsync(p, n), p, ShellIcons.ForLocal(p, true));
            }
        }
    }

    void Drives()
    {
        Header("This PC");
        PlaceRow("This PC", Icons.Computer, LocalOps.Root, n => _host.OpenLocalAsync(LocalOps.Root, n), "Drives on this computer", ShellIcons.ForStock(ShellIcons.Stock.ThisPC));
        if (OperatingSystem.IsWindows())
        {
            foreach (var d in DriveInfo.GetDrives().Where(d => d.DriveType != DriveType.Network))  // those are under Network
            {
                // The volume name comes from the background check (an empty card reader or DVD drive can be slow to answer).
                string label;
                try
                {
                    var letter = d.Name.TrimEnd('\\');
                    var kind = d.DriveType == DriveType.Removable ? "USB Drive" : d.DriveType == DriveType.CDRom ? "DVD Drive" : "Local Disk";
                    label = _facts.DriveLabels.TryGetValue(d.Name, out var named) ? named : $"{kind} ({letter})";
                }
                catch { label = d.Name; }
                var root = d.Name;
                PlaceRow(label, Icons.Drive, root, n => _host.OpenLocalAsync(root, n), root, ShellIcons.ForLocal(root, true), indent: 14);
            }
        }
        else Row("/", Icons.Drive, null, n => _host.OpenLocalAsync("/", n), indent: 14);
    }

    SidebarFacts _facts = SidebarFacts.Unknown;
    bool _probing, _probeAgain, _closed;

    /// <summary>The shares as Windows has them now. The window calls it when it comes to the front.</summary>
    public void RefreshShares() => RefreshSharesAndDrives();

    /// <summary>
    /// Asks Windows for the network shares and the drives' names on a background thread (either can wait on a server or
    /// a slow drive), then redraws if anything changed. The sidebar never waits for them.
    /// </summary>
    public void RefreshSharesAndDrives()
    {
        if (_probing) { _probeAgain = true; return; }
        var shares = App.Shares;
        Probe(Task.Run(() => SidebarFacts.Ask(shares)));
    }

    void Probe(Task<SidebarFacts> asked)
    {
        _probing = true;
        asked.ContinueWith(t => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _probing = false;
            if (_closed) return;  // the window has closed meanwhile
            var facts = t.IsCompletedSuccessfully ? t.Result : SidebarFacts.Unknown;
            var changed = !facts.SameAs(_facts);
            _facts = facts;
            if (changed) Refresh();
            if (_probeAgain) { _probeAgain = false; RefreshSharesAndDrives(); }
        }));
    }

    void Shares()
    {
        // Drawn from the last background check (RefreshSharesAndDrives).
        if (_facts.Shares.Count == 0 && !OperatingSystem.IsWindows()) return;
        var add = Icons.Button(Icons.Plus, "Map a network drive", () => _ = _host.MapShareAsync(), 12);
        add.Padding = new Thickness(4);
        Header("Network", add);
        if (_facts.Shares.Count == 0)
        {
            var hint = new TextBlock
            {
                Text = "Map a shared folder or NAS with +.", TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(8, 2, 8, 4),
            };
            hint.Res(TextBlock.ForegroundProperty, "SpTextMuted");
            _into.Children.Add(hint);
            return;
        }
        foreach (var share in _facts.Shares)
        {
            var sh = share;
            var tip = sh.RemotePath + (sh.IsConnected ? "" : " · not connected (click to reconnect)") + (sh.IsPersistent ? " · reconnects at sign-in" : "");
            var items = new List<(string, Action?)>
            {
                ("Open", () => _ = _host.OpenShareAsync(sh)),
                ("Open in New Tab", () => _ = _host.OpenShareAsync(sh, newTab: true)),
            };
            if (!sh.IsConnected) items.Add(("Reconnect", () => _ = _host.OpenShareAsync(sh)));
            items.Add(("Copy Path", () => _ = CopyAsync(sh.RemotePath)));
            items.Add(("-", null));
            items.Add((sh.IsConnected ? "Disconnect…" : "Forget…", () => _ = _host.DisconnectShareAsync(sh)));
            var row = Row(sh.Title, sh.IsSshfs ? Icons.Terminal : Icons.Share, null, n => _host.OpenShareAsync(sh, n), tip, sh.IsConnected ? Dot.Connected : Dot.None,
                          () => Menu(items.ToArray()), iconKey: sh.IsConnected ? "SpAccentText" : "SpTextMuted",
                          image: ShellIcons.ForStock(sh.IsConnected ? ShellIcons.Stock.NetworkDrive : ShellIcons.Stock.NetworkDriveOffline));
            if (!sh.IsConnected) row.Opacity = 0.6;
        }
    }

    async Task CopyAsync(string text)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } cb) await cb.SetTextAsync(text);
    }

    void Bookmarks()
    {
        List<Bookmark> marks;
        try { marks = App.Bookmarks.All(); } catch { marks = []; }
        // Always shown, so there's somewhere obvious to find and add favorites.
        var add = Icons.Button(Icons.Plus, "Add the folder you're in to Favorites (Ctrl+D)", () => CrashGuard.Run(_host.AddActiveFolderToFavoritesAsync, "sidebar: add favorite"), 11);
        add.Padding = new Thickness(6, 2);
        Header("Favorites", add);
        if (marks.Count == 0)
        {
            var hint = new TextBlock
            {
                Text = "Click ☆ in the address bar (or press Ctrl+D) to pin the folder you're in here.",
                TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(10, 0, 8, 4),
            };
            hint.Res(TextBlock.ForegroundProperty, "SpTextMuted");
            _into.Children.Add(hint);
            return;
        }
        var favorites = SafeFavorites().ToDictionary(f => f.Id);
        foreach (var b in marks)
        {
            string? colour = b.Colour;
            string where;
            switch (b.Place)
            {
                case Place.Server s when favorites.TryGetValue(s.FavoriteId, out var f):
                    colour ??= f.Colour;
                    where = $"{f.Name}: {b.Path}";
                    break;
                case Place.Alias a:
                    where = $"{a.SshAlias}: {b.Path}";
                    break;
                default:
                    where = b.Path.Length == 0 ? "This PC" : b.Path;
                    break;
            }
            var bookmark = b;
            // A folder on this PC keeps Windows' own icon for it, unless you picked one.
            var shell = b.Place is Place.Local && b.Icon == null ? ShellIcons.ForLocal(b.Path.Length == 0 ? "C:\\" : b.Path, true) : null;
            if (b.Place is Place.Local && b.Path.Length == 0) shell = ShellIcons.ForStock(ShellIcons.Stock.ThisPC);
            Row(b.Name, Icons.ForName(b.Icon, Icons.Folder), colour, n => _host.OpenBookmarkAsync(bookmark, n), where, image: shell,
                menu: () => Menu(
                    ("Open in New Tab", () => _ = _host.OpenBookmarkAsync(bookmark, true)),
                    ("Edit…", () => _ = EditAsync(Dialogs.LookForm.For(App, bookmark))),
                    ("-", null),
                    ("Remove from Favorites", () => { App.Bookmarks.Delete(bookmark.Id); App.NotifySavedItemsChanged(); })));
        }
    }

    List<Favorite> SafeFavorites()
    {
        try { return App.Favorites.All(); } catch { return []; }
    }

    void Servers()
    {
        var add = Icons.Button(Icons.Plus, "Add a server", () => { }, 12);
        add.Padding = new Thickness(4);
        // A fresh menu each time: one kept on the button breaks once the sidebar has been redrawn.
        add.Click += (_, _) =>
        {
            var menu = Menu(("Add Server…", () => _host.EditServer(null)), ("New Group…", () => _ = NewGroupAsync()));
            menu.Placement = PlacementMode.BottomEdgeAlignedRight;
            menu.Open(add);
        };
        Header("Servers", add);
        var favorites = SafeFavorites();
        List<FavoriteGroup> groups;
        try { groups = App.Groups.All(); } catch { groups = []; }
        if (favorites.Count == 0 && groups.Count == 0)
        {
            var hint = new TextBlock
            {
                Text = "Add a server with +, or pick a host from your SSH config below.", TextWrapping = TextWrapping.Wrap, FontSize = 12,
                Margin = new Thickness(8, 2, 8, 4),
            };
            hint.Res(TextBlock.ForegroundProperty, "SpTextMuted");
            _into.Children.Add(hint);
        }
        foreach (var f in favorites.Where(f => f.GroupId == null)) ServerRow(f, groups, 0);
        foreach (var g in groups)
        {
            var group = g;
            var members = favorites.Where(f => f.GroupId == g.Id).ToList();
            _looks.TryGetValue(AppearanceKey.Group(g.Id), out var look);
            var section = _into;
            var row = Row(g.Name, Icons.ForName(look?.Icon, Icons.Folder), look?.Colour, null, $"{members.Count} server{(members.Count == 1 ? "" : "s")}: click to fold", iconKey: "SpTextMuted",
                menu: () => Menu(("Edit…", () => _ = EditAsync(Dialogs.LookForm.For(App, group))), ("Add Server to It…", () => _host.EditServer(null, group: group.Id)), ("-", null), ("Delete Group", () => _ = DeleteGroupAsync(group))));
            var line = (DockPanel)row.Content!;
            var end = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(end, Dock.Right);
            line.Children.Insert(0, end);
            _into = Folding("group:" + g.Id, row, end, true);
            section.Children.Add(_into);
            foreach (var f in members) ServerRow(f, groups, 14);
            _into = section;
        }
    }

    void ServerRow(Favorite f, List<FavoriteGroup> groups, double indent)
    {
        var fav = f;
        var connected = App.Connections.IsConnected(f);
        ContextMenu ServerMenu()
        {
            var menu = Menu(
                (connected ? "Open" : "Connect", () => _ = _host.OpenFavoriteAsync(fav)),
                (connected ? "Open in New Tab" : "Connect in New Tab", () => _ = _host.OpenFavoriteAsync(fav, newTab: true)),
                ("Disconnect", connected ? () => App.Connections.Disconnect(fav) : null),
                ("-", null),
                ("Edit…", () => _host.EditServer(fav)),
                ("-", null),
                ("Delete…", () => _ = DeleteServerAsync(fav)));
            var into = new List<Control>();
            void Group(string title, bool here, Action move)
            {
                var m = new MenuItem { Header = title, ToggleType = MenuItemToggleType.Radio, IsChecked = here };
                m.Click += (_, _) => move();
                into.Add(m);
            }
            Group("No Group", fav.GroupId == null, () => MoveTo(fav, null));
            foreach (var g in groups) Group(g.Name, fav.GroupId == g.Id, () => MoveTo(fav, g.Id));
            into.Add(new Separator());
            var fresh = new MenuItem { Header = "New Group…" };
            fresh.Click += (_, _) => _ = NewGroupAsync(fav);
            into.Add(fresh);
            var items = ((List<Control>)menu.ItemsSource!).ToList();
            items.Insert(5, new MenuItem { Header = "Move to Group", ItemsSource = into });
            menu.ItemsSource = items;
            return menu;
        }
        Row(f.Name, Icons.ForName(f.Icon, Icons.Server), f.Colour, n => _host.OpenFavoriteAsync(fav, null, n), f.Subtitle,
            StateOf(f.Id, connected, App.Connections.IsConnecting(f)), ServerMenu, indent);
    }

    void MoveTo(Favorite f, string? group)
    {
        App.Groups.Move(f.Id, group);
        App.NotifySavedItemsChanged();
    }

    async Task DeleteServerAsync(Favorite f)
    {
        if (!await Dialogs.Dialogs.ConfirmAsync($"Delete “{f.Name}”?", "Its saved password and favorite folders go too. Files on the server aren't touched.", "Delete", danger: true))
            return;
        App.Connections.Disconnect(f);
        if (f.KeychainRef != null) { try { App.Secrets.Delete(f.KeychainRef); } catch { } }
        App.Favorites.Delete(f.Id);
        App.NotifySavedItemsChanged();
    }

    async Task NewGroupAsync(Favorite? into = null)
    {
        var name = await Dialogs.Dialogs.AskAsync("New group", "Groups keep servers together in the sidebar.", "", "Create", n => string.IsNullOrWhiteSpace(n) ? "" : null);
        if (name == null) return;
        var group = App.Groups.Create(name);
        if (into != null) App.Groups.Move(into.Id, group.Id);
        App.NotifySavedItemsChanged();
    }

    async Task DeleteGroupAsync(FavoriteGroup g)
    {
        if (!await Dialogs.Dialogs.ConfirmAsync($"Delete the group “{g.Name}”?", "Its servers stay, outside any group.", "Delete Group")) return;
        App.Groups.Delete(g.Id);
        App.Appearances.Remove(AppearanceKey.Group(g.Id));
        App.NotifySavedItemsChanged();
    }

    void ConfigHosts()
    {
        var saved = SafeFavorites().Where(f => f.SshAlias != null && f.Host == null && f.Username == null && f.Port == null)
                                   .Select(f => f.SshAlias!).ToHashSet();
        var hosts = App.SshConfigHosts().Where(h => !saved.Contains(h)).ToList();
        if (hosts.Count == 0) return;
        Header("SSH Config");
        foreach (var h in hosts)
        {
            var alias = h;
            _looks.TryGetValue(AppearanceKey.Host(h), out var look);
            var target = new Shellpane.Core.Ssh.SshTarget(h);
            var connected = App.Connections.IsConnected(target);
            Row(h, Icons.ForName(look?.Icon, Icons.Server), look?.Colour, n => _host.OpenAliasAsync(alias, null, n), $"Host {h} in ~/.ssh/config",
                StateOf(ConnectionManager.KeyOf(target), connected, App.Connections.IsConnecting(target)),
                () => Menu((connected ? "Open" : "Connect", () => _ = _host.OpenAliasAsync(alias)),
                     (connected ? "Open in New Tab" : "Connect in New Tab", () => _ = _host.OpenAliasAsync(alias, newTab: true)),
                     ("Disconnect", connected ? () => App.Connections.Disconnect(target) : null),
                     ("-", null),
                     ("Edit…", () => _ = EditAsync(Dialogs.LookForm.ForHost(App, alias))),
                     ("Save as Server…", () => _host.EditServer(null, alias))));
        }
    }

    Dictionary<string, Appearance> SafeAppearances()
    {
        try { return App.Appearances.All(); } catch { return []; }
    }

    void Syncs()
    {
        List<Synclet> syncs;
        try { syncs = App.Synclets.All(); } catch { syncs = []; }
        if (syncs.Count == 0) return;
        Header("Syncs");
        foreach (var s in syncs)
        {
            var synclet = s;
            _looks.TryGetValue(AppearanceKey.Synclet(s.Id), out var look);
            Row(s.Name, Icons.ForName(look?.Icon, Icons.Sync), look?.Colour, _ => { _host.OpenSynclet(synclet); return Task.CompletedTask; }, $"{s.LeftPath} ⇄ {s.RightPath}",
                menu: () => Menu(("Open…", () => _host.OpenSynclet(synclet)),
                           ("Edit…", () => _ = EditAsync(Dialogs.LookForm.For(App, synclet))),
                           ("-", null),
                           ("Delete", () => { App.Synclets.Delete(synclet.Id); App.Appearances.Remove(AppearanceKey.Synclet(synclet.Id)); App.NotifySavedItemsChanged(); })));
        }
    }
}
