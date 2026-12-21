using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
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
    void EditServer(Favorite? favorite, string? alias = null);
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

    public Sidebar(ISidebarHost host)
    {
        _host = host;
        var scroll = new ScrollViewer { Content = _stack, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        Content = scroll;
        this.Res(BackgroundProperty, "SpSurface");
        Refresh();
        RefreshSharesAndDrives();
        host.App.SavedItemsChanged += Refresh;
        host.App.Connections.Changed += Refresh;
    }

    AppServices App => _host.App;

    public void Refresh()
    {
        _stack.Children.Clear();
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
        var dock = new DockPanel { Margin = new Thickness(8, _stack.Children.Count == 0 ? 0 : 14, 2, 4) };
        if (accessory != null) { DockPanel.SetDock(accessory, Dock.Right); dock.Children.Add(accessory); }
        dock.Children.Add(text);
        _stack.Children.Add(dock);
    }

    Button Row(string label, string icon, string? colour, Func<bool, Task>? open, string? tip = null, bool connected = false,
               ContextMenu? menu = null, double indent = 0, string? iconKey = null, Avalonia.Media.Imaging.Bitmap? image = null)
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
        if (connected)
        {
            var dot = new Avalonia.Controls.Shapes.Ellipse { Width = 7, Height = 7, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 2, 0) };
            dot.Res(Avalonia.Controls.Shapes.Shape.FillProperty, "SpSuccess");
            ToolTip.SetTip(dot, "Connected");
            DockPanel.SetDock(dot, Dock.Right);
            content.Children.Add(dot);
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
            ContextMenu = menu,
        };
        if (tip != null) ToolTip.SetTip(b, tip);
        if (open != null)
        {
            b.Click += (_, _) => CrashGuard.Run(() => open(false), "sidebar: " + label);
            b.AddHandler(PointerReleasedEvent, (_, e) =>
            {
                if (e.InitialPressMouseButton == MouseButton.Middle) CrashGuard.Run(() => open(true), "sidebar: " + label);  // middle click: a new tab
            }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        }
        _stack.Children.Add(b);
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
        Row("Home", Icons.Home, null, n => _host.OpenLocalAsync(home, n), home, image: null);
        var downloads = Path.Combine(home, "Downloads");
        var quick = new List<(string Name, string Path, string Icon)>
        {
            ("Desktop", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Icons.Desktop),
            ("Downloads", downloads, Icons.Download),
            ("Documents", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), Icons.Document),
            ("Pictures", Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), Icons.Pictures),
            ("Music", Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), Icons.Music),
            ("Videos", Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), Icons.Videos),
        };
        var existing = quick.Where(q => !string.IsNullOrEmpty(q.Path) && Directory.Exists(q.Path)).ToList();
        if (existing.Count > 0)
        {
            Header("Quick access");
            foreach (var (name, path, icon) in existing)
            {
                var p = path;
                Row(name, icon, null, n => _host.OpenLocalAsync(p, n), p, image: ShellIcons.ForLocal(p, true),
                    menu: Menu(("Open", () => _ = _host.OpenLocalAsync(p)), ("Open in New Tab", () => _ = _host.OpenLocalAsync(p, true))));
            }
        }
    }

    void Drives()
    {
        Header("This PC");
        Row("This PC", Icons.Computer, null, n => _host.OpenLocalAsync(LocalOps.Root, n), "Drives on this computer",
            image: ShellIcons.ForStock(ShellIcons.Stock.ThisPC));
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
                    label = _driveLabels.TryGetValue(d.Name, out var named) ? named : $"{kind} ({letter})";
                }
                catch { label = d.Name; }
                var root = d.Name;
                Row(label, Icons.Drive, null, n => _host.OpenLocalAsync(root, n), root, indent: 14, image: ShellIcons.ForLocal(root, true));
            }
        }
        else Row("/", Icons.Drive, null, n => _host.OpenLocalAsync("/", n), indent: 14);
    }

    IReadOnlyList<NetworkShare> _shares = [];

    Dictionary<string, string> _driveLabels = new();
    bool _probing, _probeAgain;

    /// <summary>The shares as Windows has them now. The window calls it when it comes to the front.</summary>
    public void RefreshShares() => RefreshSharesAndDrives();

    /// <summary>
    /// Asks Windows for the network shares and the drives' names on a background thread (either can wait on a server or
    /// a slow drive), then redraws if anything changed. The sidebar never waits for them.
    /// </summary>
    public void RefreshSharesAndDrives()
    {
        if (_probing) { _probeAgain = true; return; }
        _probing = true;
        var shares = App.Shares;
        Task.Run(() =>
        {
            IReadOnlyList<NetworkShare> found;
            try { found = shares.List(); } catch { found = []; }
            var labels = new Dictionary<string, string>();
            if (OperatingSystem.IsWindows())
            {
                foreach (var d in DriveInfo.GetDrives())
                {
                    try
                    {
                        if (d.DriveType != DriveType.Network && d.IsReady && !string.IsNullOrEmpty(d.VolumeLabel))
                            labels[d.Name] = $"{d.VolumeLabel} ({d.Name.TrimEnd('\\')})";
                    }
                    catch { }
                }
            }
            return (found, labels);
        }).ContinueWith(t => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _probing = false;
            if (VisualRoot == null) return;  // the window has closed meanwhile
            var (found, labels) = t.IsCompletedSuccessfully ? t.Result : ((IReadOnlyList<NetworkShare>)[], new Dictionary<string, string>());
            var changed = !found.SequenceEqual(_shares) || labels.Count != _driveLabels.Count || labels.Any(kv => !_driveLabels.TryGetValue(kv.Key, out var v) || v != kv.Value);
            _shares = found;
            _driveLabels = labels;
            if (changed) Refresh();
            if (_probeAgain) { _probeAgain = false; RefreshSharesAndDrives(); }
        }));
    }

    void Shares()
    {
        // Drawn from the last background check (RefreshSharesAndDrives).
        if (_shares.Count == 0 && !OperatingSystem.IsWindows()) return;
        var add = Icons.Button(Icons.Plus, "Map a network drive", () => _ = _host.MapShareAsync(), 12);
        add.Padding = new Thickness(4);
        Header("Network", add);
        if (_shares.Count == 0)
        {
            var hint = new TextBlock
            {
                Text = "Map a shared folder or NAS with +.", TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(8, 2, 8, 4),
            };
            hint.Res(TextBlock.ForegroundProperty, "SpTextMuted");
            _stack.Children.Add(hint);
            return;
        }
        foreach (var share in _shares)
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
            var row = Row(sh.Title, sh.IsSshfs ? Icons.Terminal : Icons.Share, null, n => _host.OpenShareAsync(sh, n), tip, sh.IsConnected,
                          Menu(items.ToArray()), iconKey: sh.IsConnected ? "SpAccentText" : "SpTextMuted",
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
            _stack.Children.Add(hint);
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
                menu: Menu(
                    ("Open in New Tab", () => _ = _host.OpenBookmarkAsync(bookmark, true)),
                    ("Rename…", () => _ = RenameBookmarkAsync(bookmark)),
                    ("-", null),
                    ("Remove from Favorites", () => { App.Bookmarks.Delete(bookmark.Id); App.NotifySavedItemsChanged(); })));
        }
    }

    async Task RenameBookmarkAsync(Bookmark b)
    {
        var name = await Dialogs.Dialogs.AskAsync("Rename favorite folder", "Name in the sidebar:", b.Name, "Rename",
            n => string.IsNullOrWhiteSpace(n) ? "" : null);
        if (name == null) return;
        App.Bookmarks.Rename(b.Id, name);
        App.NotifySavedItemsChanged();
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
            _stack.Children.Add(hint);
        }
        foreach (var f in favorites.Where(f => f.GroupId == null)) ServerRow(f, groups, 0);
        foreach (var g in groups)
        {
            var group = g;
            var members = favorites.Where(f => f.GroupId == g.Id).ToList();
            Row(g.Name, Icons.Folder, null, null, $"{members.Count} server{(members.Count == 1 ? "" : "s")}", iconKey: "SpTextMuted",
                menu: Menu(("Rename Group…", () => _ = RenameGroupAsync(group)), ("Delete Group", () => _ = DeleteGroupAsync(group))));
            foreach (var f in members) ServerRow(f, groups, 14);
        }
    }

    void ServerRow(Favorite f, List<FavoriteGroup> groups, double indent)
    {
        var fav = f;
        var connected = App.Connections.IsConnected(f.Id);
        var moveItems = new List<(string, Action?)> { ("Move to: No Group", fav.GroupId == null ? null : () => MoveTo(fav, null)) };
        moveItems.AddRange(groups.Select(g => ($"Move to: {g.Name}", fav.GroupId == g.Id ? null : (Action?)(() => MoveTo(fav, g.Id)))));
        var items = new List<(string, Action?)>
        {
            ("Connect", () => _ = _host.OpenFavoriteAsync(fav)),
            ("Connect in New Tab", () => _ = _host.OpenFavoriteAsync(fav, newTab: true)),
            ("Edit…", () => _host.EditServer(fav)),
            ("Disconnect", connected ? () => App.Connections.Disconnect(fav.Id) : null),
            ("-", null),
        };
        items.AddRange(moveItems);
        items.Add(("-", null));
        items.Add(("Delete…", () => _ = DeleteServerAsync(fav)));
        Row(f.Name, Icons.ForName(f.Icon, Icons.Server), f.Colour, n => _host.OpenFavoriteAsync(fav, null, n), f.Subtitle,
            connected, Menu(items.ToArray()), indent);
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
        App.Connections.Disconnect(f.Id);
        if (f.KeychainRef != null) { try { App.Secrets.Delete(f.KeychainRef); } catch { } }
        App.Favorites.Delete(f.Id);
        App.NotifySavedItemsChanged();
    }

    async Task NewGroupAsync()
    {
        var name = await Dialogs.Dialogs.AskAsync("New group", "Groups keep servers together in the sidebar.", "", "Create", n => string.IsNullOrWhiteSpace(n) ? "" : null);
        if (name == null) return;
        App.Groups.Create(name);
        App.NotifySavedItemsChanged();
    }

    async Task RenameGroupAsync(FavoriteGroup g)
    {
        var name = await Dialogs.Dialogs.AskAsync("Rename group", "", g.Name, "Rename", n => string.IsNullOrWhiteSpace(n) ? "" : null);
        if (name == null) return;
        App.Groups.Rename(g.Id, name);
        App.NotifySavedItemsChanged();
    }

    async Task DeleteGroupAsync(FavoriteGroup g)
    {
        if (!await Dialogs.Dialogs.ConfirmAsync($"Delete the group “{g.Name}”?", "Its servers stay, outside any group.", "Delete Group")) return;
        App.Groups.Delete(g.Id);
        App.NotifySavedItemsChanged();
    }

    void ConfigHosts()
    {
        var saved = SafeFavorites().Where(f => f.SshAlias != null && f.Host == null && f.Username == null && f.Port == null)
                                   .Select(f => f.SshAlias!).ToHashSet();
        var hosts = App.SshConfigHosts().Where(h => !saved.Contains(h)).ToList();
        if (hosts.Count == 0) return;
        Header("SSH Config");
        var appearances = SafeAppearances();
        foreach (var h in hosts)
        {
            var alias = h;
            appearances.TryGetValue(AppearanceKey.Host(h), out var look);
            var connected = App.Connections.IsConnected("adhoc:" + h + ":0");
            Row(h, Icons.ForName(look?.Icon, Icons.Server), look?.Colour, n => _host.OpenAliasAsync(alias, null, n), $"Host {h} in ~/.ssh/config", connected,
                Menu(("Connect", () => _ = _host.OpenAliasAsync(alias)),
                     ("Connect in New Tab", () => _ = _host.OpenAliasAsync(alias, newTab: true)),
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
            Row(s.Name, Icons.Sync, null, _ => { _host.OpenSynclet(synclet); return Task.CompletedTask; }, $"{s.LeftPath} ⇄ {s.RightPath}",
                menu: Menu(("Open…", () => _host.OpenSynclet(synclet)),
                           ("Delete", () => { App.Synclets.Delete(synclet.Id); App.NotifySavedItemsChanged(); })));
        }
    }
}
