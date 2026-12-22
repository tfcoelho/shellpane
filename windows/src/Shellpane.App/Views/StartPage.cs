using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Shellpane.App.Services;
using Shellpane.App.Theme;
using Shellpane.Core.Storage;
using Shellpane.Core.Transfer;

namespace Shellpane.App.Views;

/// <summary>What a pane with nothing open shows: your servers, SSH hosts, favorite folders and this PC, one click away.</summary>
sealed class StartPage : UserControl
{
    readonly AppServices _app;
    readonly ISidebarHost? _host;
    readonly Action _activate;
    readonly StackPanel _stack = new() { Spacing = 4, Margin = new Thickness(20, 16) };

    public StartPage(AppServices app, ISidebarHost? host, Action activate)
    {
        _app = app;
        _host = host;
        _activate = activate;
        Content = new ScrollViewer { Content = _stack, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        AttachedToVisualTree += (_, _) => { app.SavedItemsChanged += Fill; app.Connections.Changed += Fill; Fill(); };
        DetachedFromVisualTree += (_, _) => { app.SavedItemsChanged -= Fill; app.Connections.Changed -= Fill; };
    }

    static List<T> Safe<T>(Func<List<T>> read)
    {
        try { return read(); } catch { return []; }
    }

    void Fill()
    {
        _stack.Children.Clear();
        if (_host is not { } host) return;
        var looks = new Dictionary<string, Appearance>();
        try { looks = _app.Appearances.All(); } catch { }

        var favorites = Safe(_app.Favorites.All);
        var servers = Section("Servers");
        foreach (var f in favorites)
            Tile(servers, f.Name, f.Subtitle, Icons.ForName(f.Icon, Icons.Server), f.Colour, () => host.OpenFavoriteAsync(f), connected: _app.Connections.IsConnected(f));
        Tile(servers, "Add Server…", "Save a server to open with one click", Icons.Plus, null, () => { host.EditServer(null); return Task.CompletedTask; }, muted: true);

        var saved = favorites.Where(f => f.SshAlias != null).Select(f => f.SshAlias!).ToHashSet();
        var hosts = _app.SshConfigHosts().Where(h => !saved.Contains(h)).ToList();
        if (hosts.Count > 0)
        {
            var section = Section("SSH Hosts");
            foreach (var h in hosts)
            {
                looks.TryGetValue(AppearanceKey.Host(h), out var look);
                Tile(section, h, "From your SSH config", Icons.ForName(look?.Icon, Icons.Server), look?.Colour, () => host.OpenAliasAsync(h), connected: _app.Connections.IsConnected(new Shellpane.Core.Ssh.SshTarget(h)));
            }
        }

        var marks = Safe(_app.Bookmarks.All);
        if (marks.Count > 0)
        {
            var names = favorites.ToDictionary(f => f.Id);
            var section = Section("Favorite Folders");
            foreach (var b in marks)
            {
                var (where, colour) = b.Place switch
                {
                    Place.Server s when names.TryGetValue(s.FavoriteId, out var f) => ($"{f.Name}: {b.Path}", b.Colour ?? f.Colour),
                    Place.Alias a => ($"{a.SshAlias}: {b.Path}", b.Colour),
                    _ => (b.Path.Length == 0 ? "This PC" : b.Path, b.Colour),
                };
                var image = b.Place is Place.Local && b.Icon == null && b.Path.Length > 0 ? ShellIcons.ForLocal(b.Path, true) : null;
                Tile(section, b.Name, where, Icons.ForName(b.Icon, Icons.Folder), colour, () => host.OpenBookmarkAsync(b), image);
            }
        }

        var here = Section("This PC");
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Tile(here, "Home", home, Icons.Home, null, () => host.OpenLocalAsync(home));
        foreach (var (name, path, icon) in SidebarFacts.QuickAccess())
            Tile(here, name, path, icon, null, () => host.OpenLocalAsync(path), ShellIcons.ForLocal(path, true));
        Tile(here, "This PC", "Drives on this computer", Icons.Computer, null, () => host.OpenLocalAsync(LocalOps.Root), ShellIcons.ForStock(ShellIcons.Stock.ThisPC));
    }

    TilePanel Section(string title)
    {
        var text = new TextBlock { Text = title, FontSize = 12, FontWeight = FontWeight.SemiBold, Margin = new Thickness(6, _stack.Children.Count == 0 ? 0 : 14, 0, 2) };
        text.Res(TextBlock.ForegroundProperty, "SpTextMuted");
        _stack.Children.Add(text);
        var wrap = new TilePanel();
        _stack.Children.Add(wrap);
        return wrap;
    }

    void Tile(TilePanel into, string title, string detail, string icon, string? colour, Func<Task> open, Avalonia.Media.Imaging.Bitmap? image = null, bool connected = false, bool muted = false)
    {
        var row = new DockPanel();
        Control glyph = image != null && colour is null or "none" ? Icons.Image(image, icon, 24)
            : Icons.Make(icon, 20, colour is null or "none" ? muted ? "SpTextMuted" : "SpAccentText" : Palette.ConnectionKey(colour));
        glyph.Margin = new Thickness(0, 0, 10, 0);
        glyph.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(glyph, Dock.Left);
        row.Children.Add(glyph);
        if (connected)
        {
            var dot = Icons.Dot("green", 7);
            DockPanel.SetDock(dot, Dock.Right);
            row.Children.Add(dot);
        }
        var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        words.Children.Add(new TextBlock { Text = title, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis });
        words.Children.Add(new TextBlock { Text = detail, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis }.Res(TextBlock.ForegroundProperty, "SpTextMuted"));
        row.Children.Add(words);
        var b = new Button
        {
            Content = row, Padding = new Thickness(10, 6), CornerRadius = new CornerRadius(8),
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Center, BorderThickness = new Thickness(1), Tag = title,
        };
        b.Res(Button.BackgroundProperty, "SpSurface");
        b.Res(Button.BorderBrushProperty, "SpBorder");
        ToolTip.SetTip(b, detail);
        b.Click += (_, _) => { _activate(); CrashGuard.Run(open, "start page: " + title); };
        into.Children.Add(b);
    }
}

/// <summary>Tiles in as many columns as fit, sharing the width.</summary>
sealed class TilePanel : Panel
{
    const double Smallest = 190, TileHeight = 52, Gap = 8;

    static int Columns(double width) => Math.Max(1, (int)((width + Gap) / (Smallest + Gap)));

    protected override Size MeasureOverride(Size available)
    {
        var width = double.IsInfinity(available.Width) ? Smallest : available.Width;
        var columns = Columns(width);
        var tile = new Size(Math.Max(0, (width - Gap * (columns - 1)) / columns), TileHeight);
        foreach (var c in Children) c.Measure(tile);
        var rows = (Children.Count + columns - 1) / columns;
        return new Size(width, Math.Max(0, rows * (TileHeight + Gap) - Gap));
    }

    protected override Size ArrangeOverride(Size final)
    {
        var columns = Columns(final.Width);
        var width = Math.Min(320, Math.Max(0, (final.Width - Gap * (columns - 1)) / columns));
        for (var i = 0; i < Children.Count; i++)
            Children[i].Arrange(new Rect(i % columns * (width + Gap), i / columns * (TileHeight + Gap), width, TileHeight));
        return final;
    }
}
