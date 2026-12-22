using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Shellpane.App.Services;
using Shellpane.App.Theme;
using Shellpane.Core.Sftp;
using Shellpane.Core.Ssh;
using Shellpane.Core.Storage;

namespace Shellpane.App.Dialogs;

/// <summary>Ctrl+K: a typed address or an SSH config host, without saving it first.</summary>
public static class ConnectDialog
{
    public static async Task<(SshTarget Target, string? Password, bool Save)?> AskAsync(AppServices app)
    {
        var d = new DialogWindow("Connect to a server", "An address such as deploy@example.com:2222, or a Host from your SSH config.", width: 460);
        var hosts = app.SshConfigHosts();
        var address = new AutoCompleteBox { ItemsSource = hosts, FilterMode = AutoCompleteFilterMode.StartsWith, Watermark = "user@host:port", MinimumPrefixLength = 0 };
        var password = new TextBox { PasswordChar = '•', Watermark = "Only if the server asks for one" };
        var save = new CheckBox { Content = "Save in the sidebar" };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, IsVisible = false }.Res(TextBlock.ForegroundProperty, "SpDanger");
        d.AddContent(Field("Server", address));
        d.AddContent(Field("Password (optional)", password));
        d.AddContent(save);
        d.AddContent(error);
        d.AddButton("Cancel", null, isCancel: true);
        var ok = d.AddButton("Connect", "ok", isDefault: true);
        void Check()
        {
            var text = address.Text ?? "";
            var t = SshTarget.Parse(text);
            ok.IsEnabled = t != null;
            error.IsVisible = text.Trim().Length > 0 && t == null;
            error.Text = "That address has characters SSH won't accept.";
        }
        address.TextChanged += (_, _) => Check();
        Check();
        d.Opened += (_, _) => address.Focus();
        if (await d.ShowAsync<string>() != "ok") return null;
        var target = SshTarget.Parse(address.Text ?? "");
        if (target == null) return null;
        return (target, string.IsNullOrEmpty(password.Text) ? null : password.Text, save.IsChecked == true);
    }

    static Control Field(string label, Control c) => Dialogs.Field(label, c);
}

/// <summary>Add or edit a saved server.</summary>
public sealed class ServerForm : DialogWindow
{
    public enum Outcome { Saved, Connect }

    readonly AppServices _app;
    readonly Favorite? _original;
    readonly TextBox _name = new();
    readonly AutoCompleteBox _server = new() { FilterMode = AutoCompleteFilterMode.StartsWith, MinimumPrefixLength = 0, Watermark = "example.com or an SSH config Host" };
    readonly TextBox _port = new() { Watermark = "22" };
    readonly TextBox _user = new() { Watermark = "From your SSH config" };
    readonly ComboBox _auth = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    readonly AutoCompleteBox _key = new() { Watermark = @"C:\Users\you\.ssh\id_ed25519", FilterMode = AutoCompleteFilterMode.None, MinimumPrefixLength = 0 };
    readonly TextBox _password = new() { PasswordChar = '•' };
    readonly TextBox _initial = new() { Watermark = "Your home folder" };
    readonly LookPicker _look;
    readonly ComboBox _group = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    readonly TextBlock _error = new TextBlock { TextWrapping = TextWrapping.Wrap, IsVisible = false }.Res(TextBlock.ForegroundProperty, "SpDanger");
    readonly TextBlock _resolved = new TextBlock { FontSize = 11, TextWrapping = TextWrapping.Wrap }.Res(TextBlock.ForegroundProperty, "SpTextMuted");
    readonly Control _keyRow, _passwordRow;
    readonly List<FavoriteGroup> _groups;
    readonly HashSet<string> _configHosts;

    public ServerForm(AppServices app, Favorite? favorite, string? alias = null, string? group = null)
        : base(favorite == null ? "Add a server" : $"Edit “{favorite.Name}”", null, width: 580)
    {
        _app = app;
        _original = favorite;
        _configHosts = app.SshConfigHosts().ToHashSet();
        _server.ItemsSource = _configHosts.ToList();
        _auth.ItemsSource = Enum.GetValues<AuthMethod>().Select(a => a.Title()).ToList();
        _groups = app.Groups.All();
        _group.ItemsSource = new[] { "No group" }.Concat(_groups.Select(g => g.Name)).ToList();

        var f = favorite ?? new Favorite { SshAlias = alias, Name = alias ?? "", GroupId = group };
        if (favorite == null && alias != null)
        {
            // Saving an SSH host as a server keeps the look it has.
            try { if (app.Appearances.All().TryGetValue(AppearanceKey.Host(alias), out var look)) f = f with { Icon = look.Icon, Colour = look.Colour }; } catch { }
        }
        _look = new LookPicker(Icons.ServerChoices, "server.rack", f.Icon, f.Colour);
        _key.ItemsSource = SshKeys();
        _name.Text = f.Name;
        _server.Text = f.SshAlias ?? f.Host ?? "";
        _port.Text = f.Port?.ToString() ?? "";
        _user.Text = f.Username ?? "";
        _auth.SelectedIndex = (int)f.Auth;
        _key.Text = f.KeyPath ?? "";
        _initial.Text = f.InitialPath ?? "";
        _group.SelectedIndex = f.GroupId == null ? 0 : _groups.FindIndex(g => g.Id == f.GroupId) + 1;
        var hasSaved = f.KeychainRef != null && SafeHasSecret(f.KeychainRef);
        _password.Watermark = hasSaved ? "Saved (leave empty to keep it)" : "Asked when you connect if left empty";

        var browse = new Button { Content = "Browse…" };
        browse.Click += async (_, _) => await BrowseKeyAsync();
        var keyLine = new DockPanel();
        DockPanel.SetDock(browse, Dock.Right);
        browse.Margin = new Thickness(6, 0, 0, 0);
        keyLine.Children.Add(browse);
        keyLine.Children.Add(_key);
        _keyRow = Dialogs.Field("Key file", keyLine);
        _passwordRow = Dialogs.Field("Password", _password, "Kept in Windows Credential Manager, never in Shellpane's files.");

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,12,*"), RowDefinitions = new RowDefinitions("Auto,8,Auto,8,Auto,8,Auto,8,Auto,8,Auto,8,Auto") };
        void Put(Control c, int row, int col, int span = 1)
        {
            Grid.SetRow(c, row);
            Grid.SetColumn(c, col);
            Grid.SetColumnSpan(c, span);
            grid.Children.Add(c);
        }
        Put(Dialogs.Field("Name", _name), 0, 0);
        Put(Dialogs.Field("Group", _group), 0, 2);
        Put(Dialogs.Field("Server", _server), 2, 0);
        Put(Dialogs.Field("Port", _port), 2, 2);
        Put(Dialogs.Field("Username", _user), 4, 0);
        Put(Dialogs.Field("Authentication", _auth), 4, 2);
        Put(_resolved, 6, 0, 3);
        _resolved.IsVisible = false;
        Put(_keyRow, 8, 0, 3);
        Put(_passwordRow, 8, 0, 3);
        Put(Dialogs.Field("Start in folder", _initial), 10, 0, 3);
        Put(_look, 12, 0, 3);
        AddContent(_look.Preview);
        void Describe()
        {
            var server = (_server.Text ?? "").Trim();
            _look.Describe(_name.Text.NilIfEmpty() ?? (server.Length > 0 ? server : "New server"), (_user.Text.NilIfEmpty() is { } u ? u + "@" : "") + server);
        }
        _name.TextChanged += (_, _) => Describe();
        _server.TextChanged += (_, _) => Describe();
        _user.TextChanged += (_, _) => Describe();
        Describe();
        AddContent(grid);
        AddContent(_error);

        if (favorite != null)
        {
            AddActionButton("Delete…", async () =>
            {
                if (!await Dialogs.ConfirmAsync($"Delete “{favorite.Name}”?", "Its saved password and favorite folders go too.", "Delete", danger: true)) return;
                app.Connections.Disconnect(favorite);
                if (favorite.KeychainRef != null) { try { app.Secrets.Delete(favorite.KeychainRef); } catch { } }
                app.Favorites.Delete(favorite.Id);
                Close(Outcome.Saved);
            }, leading: true);
            if (hasSaved)
                AddActionButton("Forget Password", () =>
                {
                    try { app.Secrets.Delete(favorite.KeychainRef!); } catch { }
                    _password.Watermark = "Asked when you connect if left empty";
                }, leading: true);
        }
        AddButton("Cancel", null, isCancel: true);
        AddCommandButton("Save", () => Submit(Outcome.Saved));
        AddCommandButton("Save and Connect", () => Submit(Outcome.Connect), isDefault: true);

        _auth.SelectionChanged += (_, _) => UpdateAuthRows();
        _server.TextChanged += (_, _) => _ = ShowResolvedAsync();
        UpdateAuthRows();
        _ = ShowResolvedAsync();
        Opened += (_, _) => (string.IsNullOrEmpty(_name.Text) ? _name : (Control)_server).Focus();
    }

    /// <summary>The favorite as saved, after Save.</summary>
    public Favorite? Saved { get; private set; }

    bool SafeHasSecret(string reference)
    {
        try { return _app.Secrets.Get(reference) != null; } catch { return false; }
    }

    void UpdateAuthRows()
    {
        var auth = (AuthMethod)Math.Max(0, _auth.SelectedIndex);
        _keyRow.IsVisible = auth == AuthMethod.Key;
        _passwordRow.IsVisible = auth == AuthMethod.Password;
    }

    async Task ShowResolvedAsync()
    {
        var text = (_server.Text ?? "").Trim();
        if (!_configHosts.Contains(text)) { _resolved.Text = ""; _resolved.IsVisible = false; return; }
        var r = await SshConfig.ResolveAsync(text, _app.SshConfigFile);
        if ((_server.Text ?? "").Trim() == text)
        {
            _resolved.Text = r == null ? "" : $"From your SSH config: {r.Summary}. Fields you fill in here win.";
            _resolved.IsVisible = r != null;
        }
    }

    /// <summary>The private keys in ~/.ssh: the ones with a .pub beside them.</summary>
    static List<string> SshKeys()
    {
        try
        {
            return Directory.EnumerateFiles(Path.Combine(SshConfig.Home, ".ssh"), "*.pub").Select(p => p[..^4]).Where(File.Exists).Order().ToList();
        }
        catch { return []; }
    }

    async Task BrowseKeyAsync()
    {
        var start = Path.Combine(SshConfig.Home, ".ssh");
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose a private key",
            AllowMultiple = false,
            SuggestedStartLocation = Directory.Exists(start) ? await StorageProvider.TryGetFolderFromPathAsync(start) : null,
        });
        if (files.Count > 0 && files[0].TryGetLocalPath() is string p) _key.Text = p;
    }

    void Submit(Outcome outcome)
    {
        var server = (_server.Text ?? "").Trim();
        var isAlias = _configHosts.Contains(server);
        int? port = null;
        if (!string.IsNullOrWhiteSpace(_port.Text))
        {
            if (!int.TryParse(_port.Text.Trim(), out var p)) { ShowError("The port must be a number from 1 to 65535."); return; }
            port = p;
        }
        var f = (_original ?? new Favorite()) with
        {
            Name = string.IsNullOrWhiteSpace(_name.Text) ? server : _name.Text.Trim(),
            SshAlias = isAlias ? server : null,
            Host = isAlias ? null : server,
            Port = port,
            Username = _user.Text.NilIfEmpty(),
            Auth = (AuthMethod)Math.Max(0, _auth.SelectedIndex),
            KeyPath = _key.Text.NilIfEmpty(),
            InitialPath = _initial.Text.NilIfEmpty(),
            Colour = _look.Colour,
            Icon = _look.ChosenIcon,
            GroupId = _group.SelectedIndex <= 0 ? null : _groups[_group.SelectedIndex - 1].Id,
            KeychainRef = _original?.KeychainRef ?? Guid.NewGuid().ToString().ToUpperInvariant(),
        };
        var errors = f.Validate();
        if (errors.Count > 0) { ShowError(errors[0]); return; }
        try
        {
            _app.Favorites.Save(f);
            if (!string.IsNullOrEmpty(_password.Text) && f.KeychainRef != null)
                _app.Secrets.Set(_password.Text, f.KeychainRef, "Shellpane: " + f.Name);
        }
        catch (Exception e) { ShowError(e.Message); return; }
        Saved = f;
        Close(outcome);
    }

    void ShowError(string message)
    {
        _error.Text = message;
        _error.IsVisible = true;
    }
}

/// <summary>Get Info: where it is, how big, when it changed, its permissions (editable on a server).</summary>
public sealed class InfoDialog : DialogWindow
{
    public InfoDialog(AppServices app, Views.PaneView pane, FileEntry entry) : base(entry.Name, null, width: 460)
    {
        var a = entry.Attributes;
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        var row = 0;
        void Line(string label, string value, bool mono = false)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var l = new TextBlock { Text = label, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 3, 14, 3) };
            var v = new SelectableTextBlock { Text = value, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3) };
            if (mono) v.FontFamily = Dialogs.Mono;
            Grid.SetRow(l, row); Grid.SetRow(v, row); Grid.SetColumn(v, 1);
            grid.Children.Add(l); grid.Children.Add(v);
            row++;
        }
        var where = pane.Location is Location.Remote r ? $"{r.Session.Target.DisplayName}:{entry.Path}" : entry.Path;
        Line("Where", where, mono: true);
        Line("Kind", entry.IsDirectory ? "Folder" : entry.Attributes.FileType == FileType.Symlink ? "Link" : "File");
        if (!entry.IsDirectory) Line("Size", $"{Format.Size(a.Size ?? 0)} ({a.Size ?? 0:N0} bytes)");
        Line("Modified", a.ModificationDate?.ToLocalTime().ToString("F") ?? "");
        if (a.Uid != null) Line("Owner", $"uid {a.Uid}, gid {a.Gid}");
        if (a.Permissions != null) Line("Permissions", $"{a.PermissionString} (0{Convert.ToString(a.Permissions.Value & 0xFFF, 8)})", mono: true);
        AddContent(grid);

        if (pane.Location is Location.Remote remote && a.Permissions is uint perms)
        {
            var octal = new TextBox { Text = Convert.ToString(perms & 0xFFF, 8).PadLeft(3, '0'), Width = 90, HorizontalAlignment = HorizontalAlignment.Left, FontFamily = Dialogs.Mono };
            var error = new TextBlock().Res(TextBlock.ForegroundProperty, "SpDanger");
            AddContent(Dialogs.Field("Change permissions (octal, e.g. 644 or 755)", octal));
            AddContent(error);
            AddActionButton("Apply", async () =>
            {
                try
                {
                    var value = Convert.ToUInt32((octal.Text ?? "").Trim(), 8);
                    if (value > 0xFFF) throw new FormatException();
                    await remote.Session.Client.SetstatAsync(entry.Path, new Shellpane.Core.Sftp.FileAttributes { Permissions = value });
                    app.Log.Record(LogOperation.Chmod, entry.Path, message: Convert.ToString(value, 8), favoriteId: remote.Session.FavoriteId);
                    await pane.ReloadAsync();
                    Close();
                }
                catch (FormatException) { error.Text = "Use three or four octal digits, like 644."; }
                catch (Exception e) { error.Text = e.Message; }
            });
        }
        if (a.FileType == FileType.Symlink && pane.Location is Location.Remote rl)
        {
            var target = new SelectableTextBlock { FontFamily = Dialogs.Mono, Text = "…" };
            AddContent(Dialogs.Field("Points to", target));
            _ = Task.Run(async () =>
            {
                string text;
                try { text = await rl.Session.Client.ReadlinkAsync(entry.Path); } catch (Exception e) { text = e.Message; }
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => target.Text = text);
            });
        }
        AddButton("Close", null, isDefault: true, isCancel: true);
    }
}
