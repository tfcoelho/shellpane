using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Shellpane.App.Services;
using Shellpane.App.Theme;
using Shellpane.Core.Storage;

namespace Shellpane.App.Dialogs;

/// <summary>Colour swatches and a grid of icons, with the result shown as it'll look in the sidebar.</summary>
public sealed class LookPicker : StackPanel
{
    readonly string[] _icons;
    readonly string _standardIcon;
    readonly StackPanel _swatches = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
    readonly WrapPanel _grid = new();
    readonly ContentControl _badge = new() { Width = 40, Height = 40, HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
    readonly TextBlock _title = new() { FontSize = 15, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
    readonly TextBlock _detail = new TextBlock { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis }.Res(TextBlock.ForegroundProperty, "SpTextMuted");
    readonly Button _useDefault = new() { Content = "Use Default", FontSize = 12, Padding = new Thickness(10, 3) };

    public LookPicker(string[] icons, string standardIcon, string? icon, string? colour)
    {
        Spacing = 10;
        _icons = icons;
        _standardIcon = standardIcon;
        ChosenIcon = icon;
        Colour = colour is "none" ? null : colour;

        // The preview: what the sidebar will show.
        var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
        words.Children.Add(_title);
        words.Children.Add(_detail);
        Preview = new DockPanel();
        DockPanel.SetDock(_badge, Dock.Left);
        Preview.Children.Add(_badge);
        Preview.Children.Add(words);

        var colours = new DockPanel();
        DockPanel.SetDock(_useDefault, Dock.Right);
        colours.Children.Add(_useDefault);
        colours.Children.Add(_swatches);
        Children.Add(Dialogs.Field("Colour", colours));
        Children.Add(Dialogs.Field("Icon", _grid));
        _useDefault.Click += (_, _) => { ChosenIcon = null; Colour = null; Show(); };
        Show();
    }

    /// <summary>The icon's stored name; null is the usual one.</summary>
    public string? ChosenIcon { get; private set; }
    /// <summary>The colour's role name; null is none.</summary>
    public string? Colour { get; private set; }
    /// <summary>Put at the top of the form.</summary>
    public DockPanel Preview { get; }

    public void Describe(string name, string detail)
    {
        _title.Text = name;
        _detail.Text = detail;
        _detail.IsVisible = detail.Length > 0;
    }

    public void Choose(string? icon, string? colour)
    {
        ChosenIcon = icon == _standardIcon ? null : icon;
        Colour = colour is "none" ? null : colour;
        Show();
    }

    void Show()
    {
        var key = Colour == null ? "SpAccentText" : Palette.ConnectionKey(Colour);
        _badge.Content = Icons.Make(Icons.ForName(ChosenIcon ?? _standardIcon, Icons.Folder), 28, key);
        _useDefault.IsEnabled = ChosenIcon != null || Colour != null;
        _swatches.Children.Clear();
        foreach (var role in Palette.ConnectionRoles)
        {
            var on = (Colour ?? "none") == role;
            var dot = new Ellipse { Width = 18, Height = 18 };
            if (role == "none")
            {
                dot.Fill = Brushes.Transparent;
                dot.StrokeThickness = 1.5;
                dot.Res(Shape.StrokeProperty, "SpTextMuted");
            }
            else dot.Res(Shape.FillProperty, Palette.ConnectionKey(role));
            var b = Pick(dot, Palette.Title(role), on, 15, () => Choose(ChosenIcon, role));
            _swatches.Children.Add(b);
        }
        _grid.Children.Clear();
        foreach (var name in _icons)
        {
            var on = (ChosenIcon ?? _standardIcon) == name;
            var b = Pick(Icons.Make(Icons.ForName(name, Icons.Folder), 18, on ? key : "SpTextMuted"), Icons.TitleOf(name), on, 7, () => Choose(name, Colour));
            b.Width = 38;
            b.Height = 34;
            b.Margin = new Thickness(0, 0, 4, 4);
            _grid.Children.Add(b);
        }
    }

    static Button Pick(Control content, string tip, bool on, double corner, Action choose)
    {
        var b = new Button
        {
            Content = content, Padding = new Thickness(4), CornerRadius = new CornerRadius(corner), BorderThickness = new Thickness(2), Background = Brushes.Transparent,
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
        };
        if (on) b.Res(Button.BorderBrushProperty, "SpAccentText"); else b.BorderBrush = Brushes.Transparent;
        ToolTip.SetTip(b, tip);
        Avalonia.Automation.AutomationProperties.SetName(b, tip + (on ? ", chosen" : ""));
        b.Click += (_, _) => choose();
        return b;
    }
}

/// <summary>Edits what the sidebar shows for a favorite folder, group, sync, SSH host or place: its name, where it leads, and its look.</summary>
public sealed class LookForm : DialogWindow
{
    readonly AppServices _app;
    readonly TextBlock _error = new TextBlock { TextWrapping = TextWrapping.Wrap, IsVisible = false }.Res(TextBlock.ForegroundProperty, "SpDanger");

    LookForm(AppServices app, string kind) : base("Edit " + kind, null, width: 480) => _app = app;

    /// <summary>The colours and icons on show (for tests).</summary>
    internal LookPicker Look { get; private set; } = null!;
    internal TextBox? NameBox { get; private set; }
    internal List<PlaceField> Places { get; } = [];

    /// <summary>A folder on this PC, a saved server or an SSH host.</summary>
    internal sealed class PlaceField : StackPanel
    {
        readonly List<Place> _places = [Place.ThisPC];
        readonly ComboBox _where = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
        public TextBox PathBox { get; } = new();

        public PlaceField(AppServices app, string label, Place place, string path, bool withHosts)
        {
            Spacing = 6;
            var names = new List<string> { "This PC" };
            foreach (var f in app.Favorites.All()) { _places.Add(new Place.Server(f.Id)); names.Add(f.Name); }
            if (withHosts) foreach (var h in app.SshConfigHosts()) { _places.Add(new Place.Alias(h)); names.Add($"{h} (SSH config)"); }
            if (!_places.Contains(place)) { _places.Add(place); names.Add(place is Place.Alias a ? a.SshAlias : "A server that's gone"); }
            _where.ItemsSource = names;
            _where.SelectedIndex = _places.IndexOf(place);
            PathBox.Text = path;
            var browse = new Button { Content = "Browse…", Margin = new Thickness(6, 0, 0, 0) };
            browse.Click += async (_, _) =>
            {
                if (TopLevel.GetTopLevel(this) is not { } top) return;
                var picked = await top.StorageProvider.OpenFolderPickerAsync(new Avalonia.Platform.Storage.FolderPickerOpenOptions { Title = "Choose a folder", AllowMultiple = false });
                if (picked.Count > 0 && Avalonia.Platform.Storage.StorageProviderExtensions.TryGetLocalPath(picked[0]) is { } p) PathBox.Text = p;
            };
            _where.SelectionChanged += (_, _) => browse.IsVisible = Place is Place.Local;
            browse.IsVisible = place is Place.Local;
            var line = new DockPanel();
            DockPanel.SetDock(browse, Dock.Right);
            line.Children.Add(browse);
            line.Children.Add(PathBox);
            Children.Add(Dialogs.Field(label, _where));
            Children.Add(line);
        }

        public Place Place => _places[Math.Max(0, _where.SelectedIndex)];
    }

    void Build(string[] icons, string standard, string? icon, string? colour, string name, Func<string> detail, bool editName, Action<string, string?, string?> save, params PlaceField[] places)
    {
        Look = new LookPicker(icons, standard, icon, colour);
        AddContent(Look.Preview);
        if (editName)
        {
            NameBox = new TextBox { Text = name };
            AddContent(Dialogs.Field("Name", NameBox));
            Opened += (_, _) => { NameBox.Focus(); NameBox.SelectAll(); };
        }
        void Describe() => Look.Describe(NameBox?.Text.NilIfEmpty() ?? name, detail());
        foreach (var p in places)
        {
            Places.Add(p);
            AddContent(p);
            p.PathBox.TextChanged += (_, _) => Describe();
        }
        AddContent(Look);
        AddContent(_error);
        if (NameBox != null) NameBox.TextChanged += (_, _) => Describe();
        Describe();
        AddButton("Cancel", null, isCancel: true);
        AddCommandButton("Save", () =>
        {
            try
            {
                var typed = (NameBox?.Text ?? name).Trim();
                if (typed.Length == 0) throw new ValidationException("Give it a name.");
                save(typed, Look.ChosenIcon, Look.Colour);
                _app.NotifySavedItemsChanged();
                Close("saved");
            }
            catch (Exception e) { _error.Text = e.Message; _error.IsVisible = true; }
        }, isDefault: true);
    }

    public static LookForm For(AppServices app, Bookmark b)
    {
        var form = new LookForm(app, "Favorite Folder");
        var place = new PlaceField(app, "Folder", b.Place, b.Path, withHosts: true);
        form.Build(Icons.FolderChoices, b.Place is Place.Local ? "folder" : "folder.fill", b.Icon, b.Colour, b.Name, () => place.PathBox.Text ?? "", true, (name, icon, colour) =>
        {
            var path = (place.PathBox.Text ?? "").Trim();
            app.Bookmarks.Update(b.Id, name, place.Place, path, icon, colour);
        }, place);
        return form;
    }

    static Appearance LookOf(AppServices app, string key)
    {
        try { return app.Appearances.All().GetValueOrDefault(key) ?? new Appearance(); } catch { return new Appearance(); }
    }

    public static LookForm For(AppServices app, FavoriteGroup g)
    {
        var form = new LookForm(app, "Group");
        var key = AppearanceKey.Group(g.Id);
        var look = LookOf(app, key);
        form.Build(Icons.FolderChoices, "folder", look.Icon, look.Colour, g.Name, () => "", true, (name, icon, colour) =>
        {
            app.Groups.Rename(g.Id, name);
            app.Appearances.Set(key, new Appearance(icon, colour));
        });
        return form;
    }

    public static LookForm For(AppServices app, Synclet s)
    {
        var form = new LookForm(app, "Sync");
        var key = AppearanceKey.Synclet(s.Id);
        var look = LookOf(app, key);
        static Place Of(string? id) => id == null ? Place.ThisPC : new Place.Server(id);
        var left = new PlaceField(app, "Left folder", Of(s.LeftFavoriteId), s.LeftPath, withHosts: false);
        var right = new PlaceField(app, "Right folder", Of(s.RightFavoriteId), s.RightPath, withHosts: false);
        form.Build(["arrow.triangle.2.circlepath", .. Icons.FolderChoices], "arrow.triangle.2.circlepath", look.Icon, look.Colour, s.Name,
            () => $"{left.PathBox.Text} ⇄ {right.PathBox.Text}", true, (name, icon, colour) =>
            {
                if (string.IsNullOrWhiteSpace(left.PathBox.Text) || string.IsNullOrWhiteSpace(right.PathBox.Text)) throw new ValidationException("Choose both folders.");
                app.Synclets.Save(s with
                {
                    Name = name, LeftFavoriteId = (left.Place as Place.Server)?.FavoriteId, LeftPath = left.PathBox.Text!.Trim(),
                    RightFavoriteId = (right.Place as Place.Server)?.FavoriteId, RightPath = right.PathBox.Text!.Trim(),
                });
                app.Appearances.Set(key, new Appearance(icon, colour));
            }, left, right);
        return form;
    }

    /// <summary>A host from the SSH config: its name and address stay the config file's.</summary>
    public static LookForm ForHost(AppServices app, string alias) => ForKey(app, "SSH Host", AppearanceKey.Host(alias), alias, "From your SSH config", Icons.ServerChoices, "server.rack");

    /// <summary>A place on this PC (Desktop, a drive).</summary>
    public static LookForm ForPlace(AppServices app, string name, string path) => ForKey(app, "Place", AppearanceKey.PlaceKey(path), name, path, Icons.FolderChoices, "folder");

    static LookForm ForKey(AppServices app, string kind, string key, string name, string detail, string[] icons, string standard)
    {
        var form = new LookForm(app, kind);
        var look = LookOf(app, key);
        form.Build(icons, standard, look.Icon, look.Colour, name, () => detail, false, (_, icon, colour) => app.Appearances.Set(key, new Appearance(icon, colour)));
        return form;
    }
}
