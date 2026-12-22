using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Shellpane.App.Services;
using Shellpane.App.Theme;
using Shellpane.Core.Shares;

namespace Shellpane.App.Dialogs;

/// <summary>Map Network Drive: a share (\\server\share), a drive letter, reconnect at sign-in, and other credentials if needed.</summary>
public sealed class ShareDialog : DialogWindow
{
    readonly AppServices _app;
    readonly TextBox _path = new() { Watermark = @"\\server\share", FontFamily = Dialogs.Mono };
    readonly ComboBox _letter = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    readonly CheckBox _persistent = new() { Content = "Reconnect when I sign in", IsChecked = true };
    readonly CheckBox _otherUser = new() { Content = "Use a different username and password" };
    readonly TextBox _user = new() { Watermark = @"DOMAIN\user, or user@nas" };
    readonly TextBox _password = new() { PasswordChar = '•' };
    readonly StackPanel _credentials = new() { Spacing = 10, IsVisible = false };
    readonly TextBlock _error = new TextBlock { TextWrapping = TextWrapping.Wrap, IsVisible = false }.Res(TextBlock.ForegroundProperty, "SpDanger");
    readonly ProgressBar _busy = new() { IsIndeterminate = true, IsVisible = false, Height = 4, MinHeight = 4 };
    readonly Button _map;
    readonly IReadOnlyList<string> _letters;

    public ShareDialog(AppServices app, string? path = null, string? letter = null)
        : base("Map network drive", "A shared folder on another computer, a NAS, or an SSHFS-Win share (\\\\sshfs\\user@host).", width: 500)
    {
        _app = app;
        _letters = app.Shares.FreeLetters();
        var letterChoices = _letters.ToList();
        if (letter != null && !letterChoices.Contains(letter)) letterChoices.Insert(0, letter);
        letterChoices.Add("No letter");
        _letter.ItemsSource = letterChoices;
        _letter.SelectedIndex = letter != null ? letterChoices.IndexOf(letter) : 0;
        _path.Text = path ?? "";

        _credentials.Children.Add(Dialogs.Field("Username", _user));
        _credentials.Children.Add(Dialogs.Field("Password", _password, "Windows keeps it for this share if you reconnect at sign-in."));
        _otherUser.IsCheckedChanged += (_, _) => _credentials.IsVisible = _otherUser.IsChecked == true;

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,12,120") };
        var folder = Dialogs.Field("Folder", _path);
        var drive = Dialogs.Field("Drive", _letter);
        Grid.SetColumn(drive, 2);
        grid.Children.Add(folder);
        grid.Children.Add(drive);
        AddContent(grid);
        AddContent(_persistent);
        AddContent(_otherUser);
        AddContent(_credentials);
        AddContent(_error);
        AddContent(_busy);
        AddButton("Cancel", null, isCancel: true);
        _map = AddCommandButton("Connect", () => _ = MapAsync(), isDefault: true);
        _path.TextChanged += (_, _) => Check();
        Check();
        Opened += (_, _) => _path.Focus();
    }

    /// <summary>The share as connected, after Connect.</summary>
    public NetworkShare? Result { get; private set; }

    void Check()
    {
        var ok = NetworkShares.NormalizePath(_path.Text ?? "") != null;
        _map.IsEnabled = ok;
        _error.IsVisible = !ok && (_path.Text ?? "").Trim().Length > 2;
        _error.Text = "Use the form \\\\server\\share, for example \\\\nas\\media.";
    }

    async Task MapAsync()
    {
        var path = NetworkShares.NormalizePath(_path.Text ?? "");
        if (path == null) return;
        var choice = _letter.SelectedItem as string;
        var letter = choice is null or "No letter" ? null : choice;
        var persistent = _persistent.IsChecked == true;
        var user = _otherUser.IsChecked == true ? _user.Text : null;
        var password = _otherUser.IsChecked == true ? _password.Text : null;
        _busy.IsVisible = true;
        _map.IsEnabled = false;
        _error.IsVisible = false;
        try
        {
            // Windows can take a while to give up on a server that isn't there: keep the window responsive.
            await Task.Run(() => _app.Shares.Map(path, letter, persistent, user, password));
            _app.Log.Record(Shellpane.Core.Storage.LogOperation.Connect, path, message: "Network drive " + (letter ?? "(no letter)"));
            Result = _app.Shares.List().FirstOrDefault(s => letter != null ? s.DriveLetter == letter : string.Equals(s.RemotePath, path, StringComparison.OrdinalIgnoreCase))
                     ?? new NetworkShare(letter, path, true, persistent);
            Close("ok");
        }
        catch (ShareException e)
        {
            _error.Text = e.Message;
            _error.IsVisible = true;
            if (e.NeedsCredentials && _otherUser.IsChecked != true)
            {
                _otherUser.IsChecked = true;
                _user.Focus();
            }
        }
        catch (Exception e)
        {
            _error.Text = e.Message;
            _error.IsVisible = true;
        }
        finally
        {
            _busy.IsVisible = false;
            _map.IsEnabled = true;
        }
    }
}
