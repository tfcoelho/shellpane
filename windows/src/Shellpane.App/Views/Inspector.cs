using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Shellpane.App.Services;
using Shellpane.App.Theme;
using Shellpane.Core.Sftp;
using Shellpane.Core.Storage;
using Shellpane.Core.Transfer;

namespace Shellpane.App.Views;

/// <summary>
/// The panel at the right (Ctrl+Alt+I): what's selected in the active pane, with its permissions to change on a server, and
/// the log of what Shellpane has done.
/// </summary>
sealed class Inspector : UserControl
{
    readonly AppServices _app;
    readonly ContentControl _content = new();
    readonly RadioButton _info = new() { Content = "Info", IsChecked = true, GroupName = "inspector" };
    readonly RadioButton _log = new() { Content = "Log", GroupName = "inspector" };
    PaneView _pane;
    CancellationTokenSource? _measuring;
    List<string> _shown = [];
    readonly DispatcherTimer _soon;

    public Inspector(AppServices app, PaneView pane, Action close)
    {
        _app = app;
        _pane = pane;
        this.Res(BackgroundProperty, "SpSurface");
        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        tabs.Children.Add(_info);
        tabs.Children.Add(_log);
        var top = new DockPanel { Margin = new Thickness(12, 6, 6, 6) };
        var x = Icons.Button(Icons.Close, "Close (Ctrl+Alt+I)", close, 11);
        DockPanel.SetDock(x, Dock.Right);
        top.Children.Add(x);
        top.Children.Add(tabs);
        var root = new DockPanel();
        DockPanel.SetDock(top, Dock.Top);
        root.Children.Add(top);
        root.Children.Add(new ScrollViewer { Content = _content, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled });
        Content = root;
        _info.IsCheckedChanged += (_, _) => Fill();
        _soon = new DispatcherTimer(TimeSpan.FromMilliseconds(80), DispatcherPriority.Background, (_, _) => { _soon!.Stop(); Fill(); });
        _soon.Stop();
        void Logged() => Dispatcher.UIThread.Post(() => { if (_log.IsChecked == true) Later(); });
        AttachedToVisualTree += (_, _) => { app.Log.Recorded += Logged; Fill(); };
        DetachedFromVisualTree += (_, _) => { app.Log.Recorded -= Logged; _measuring?.Cancel(); };
    }

    public void Show(PaneView pane)
    {
        if (pane == _pane && _log.IsChecked == true) return;
        _pane = pane;
        Later();
    }

    /// <summary>Holding an arrow key moves through the list faster than this needs to follow.</summary>
    void Later() { _soon.Stop(); _soon.Start(); }

    void Fill()
    {
        if (_log.IsChecked == true) { _shown = []; _content.Content = Log(); return; }
        var rows = _pane.SelectedRows();
        // The same items as before keep what's being typed, unless they've changed.
        var now = rows.Select(r => $"{_pane.Location.Ops.Identity}|{r.Entry.Path}|{r.Entry.Attributes.Permissions}|{r.Entry.Attributes.Size}|{r.Entry.Attributes.ModificationTime}").Append(PaneView.WhereIs(_pane.CurrentTab)).ToList();
        if (now.SequenceEqual(_shown)) return;
        _shown = now;
        _measuring?.Cancel();
        _content.Content = rows.Count switch { 0 => Nothing(), 1 => One(rows[0]), _ => Several(rows) };
    }

    static StackPanel Page() => new() { Spacing = 8, Margin = new Thickness(14, 6, 14, 16) };
    static TextBlock Heading(string text) => new() { Text = text, FontSize = 15, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
    static TextBlock Muted(string text) => new TextBlock { Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap }.Res(TextBlock.ForegroundProperty, "SpTextMuted");

    static Control Line(string label, Control value)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("82,*") };
        grid.Children.Add(new TextBlock { Text = label, FontSize = 12, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 8, 0) }.Res(TextBlock.ForegroundProperty, "SpTextMuted"));
        Grid.SetColumn(value, 1);
        grid.Children.Add(value);
        return grid;
    }

    static Control Line(string label, string value, bool mono = false)
    {
        var text = new SelectableTextBlock { Text = value, FontSize = 12, TextWrapping = TextWrapping.Wrap };
        if (mono) text.FontFamily = Dialogs.Dialogs.Mono;
        return Line(label, text);
    }

    Control Nothing()
    {
        var page = Page();
        page.Children.Add(Heading(_pane.CurrentTab.Title));
        if (!_pane.IsStartPage) page.Children.Add(Line("Where", PaneView.WhereIs(_pane.CurrentTab), mono: true));
        page.Children.Add(Muted("Select a file to see its details."));
        return page;
    }

    Control Several(List<FileRow> rows)
    {
        var page = Page();
        page.Children.Add(Heading($"{rows.Count} items"));
        var files = rows.Where(r => !r.IsDirectory).ToList();
        var folders = rows.Count - files.Count;
        page.Children.Add(Line("Files", $"{files.Count}, {Format.Size(files.Aggregate(0UL, (a, r) => a + (r.Entry.Attributes.Size ?? 0)))}"));
        if (folders > 0) page.Children.Add(Line("Folders", Measure(folders.ToString(), rows.Where(r => r.IsDirectory).Select(r => r.Entry.Path).ToList())));
        if (_pane.Location is Location.Remote) page.Children.Add(Permissions(rows));
        return page;
    }

    Control One(FileRow row)
    {
        var page = Page();
        var a = row.Entry.Attributes;
        var head = new DockPanel();
        var icon = Icons.Image(row.ShellIcon, row.IsDirectory ? Icons.Folder : Icons.File, 28, row.IconBrushKey);
        icon.Margin = new Thickness(0, 0, 10, 0);
        icon.VerticalAlignment = VerticalAlignment.Top;
        DockPanel.SetDock(icon, Dock.Left);
        head.Children.Add(icon);
        var words = new StackPanel();
        words.Children.Add(new SelectableTextBlock { Text = row.Name, FontSize = 14, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        words.Children.Add(Muted(row.TypeText));
        head.Children.Add(words);
        page.Children.Add(head);
        if (row.IsDrive) { page.Children.Add(Line("Capacity", row.SizeText)); return page; }
        if (row.IsDirectory) page.Children.Add(Line("Size", Measure("", [row.Entry.Path])));
        else page.Children.Add(Line("Size", (a.Size ?? 0) < 1000 ? Format.Size(a.Size ?? 0) : $"{Format.Size(a.Size ?? 0)} ({a.Size:N0} bytes)"));
        page.Children.Add(Line("Modified", a.ModificationDate?.ToLocalTime().ToString("f") ?? ""));
        var folder = _pane.Location.Ops.Parent(row.Entry.Path);
        page.Children.Add(Line("Where", _pane.Location is Location.Remote r ? $"{r.Session.Label}:{folder}" : folder.Length == 0 ? "This PC" : folder, mono: true));
        if (a.Uid != null) page.Children.Add(Line("Owner", $"user {a.Uid}, group {a.Gid}"));
        if (row.IsLink && _pane.Location is Location.Remote link)
        {
            var target = new SelectableTextBlock { Text = "…", FontSize = 12, FontFamily = Dialogs.Dialogs.Mono, TextWrapping = TextWrapping.Wrap };
            page.Children.Add(Line("Points to", target));
            _ = PointAsync(link.Session, row.Entry.Path, target);
        }
        if (_pane.Location is Location.Remote && a.Permissions != null) page.Children.Add(Permissions([row]));
        return page;
    }

    static async Task PointAsync(RemoteSession session, string path, SelectableTextBlock into)
    {
        try { into.Text = await Task.Run(() => session.Client.ReadlinkAsync(path)); } catch (Exception e) { into.Text = e.Message; }
    }

    /// <summary>A folder's size takes reading everything in it, so it's worked out when asked for.</summary>
    Control Measure(string prefix, List<string> folders)
    {
        var text = new TextBlock { FontSize = 12, Text = prefix, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        var button = new Button { Content = "Calculate", FontSize = 12, Padding = new Thickness(10, 2) };
        var line = new StackPanel { Spacing = 4 };
        if (prefix.Length > 0) line.Children.Add(text);
        line.Children.Add(button);
        var ops = _pane.Location.Ops;
        button.Click += async (_, _) =>
        {
            var stop = _measuring = new CancellationTokenSource();
            button.IsEnabled = false;
            button.Content = "Calculating…";
            if (prefix.Length == 0 && text.Parent == null) line.Children.Insert(0, text);
            try
            {
                var last = DateTime.MinValue;
                var total = await Task.Run(() => FolderSizes.MeasureAsync(folders, ops, so =>
                {
                    if ((DateTime.UtcNow - last).TotalMilliseconds < 200) return;
                    last = DateTime.UtcNow;
                    Dispatcher.UIThread.Post(() => { if (!button.IsEnabled) text.Text = Said(so); });
                }, stop.Token));
                text.Text = Said(total);
            }
            catch (OperationCanceledException) { }
            catch (Exception e) { text.Text = e.Message; }
            button.IsEnabled = true;
            button.Content = "Calculate Again";
        };
        return line;
        string Said(FolderSize s) => (prefix.Length > 0 ? prefix + ", " : "") + $"{Format.Size(s.Bytes)}, {s.Files:N0} file{(s.Files == 1 ? "" : "s")}" + (s.Unreadable > 0 ? $" ({s.Unreadable} folder{(s.Unreadable == 1 ? "" : "s")} couldn't be read)" : "");
    }

    static readonly string[] Who = ["Owner", "Group", "Everyone"];

    /// <summary>Owner, Group and Everyone by Read, Write and Run, with the same thing as octal digits.</summary>
    Control Permissions(List<FileRow> rows)
    {
        var session = ((Location.Remote)_pane.Location).Session;
        var pane = _pane;
        var bits = (rows[0].Entry.Attributes.Permissions ?? 0) & 0xFFF;
        var page = new StackPanel { Spacing = 6, Margin = new Thickness(0, 10, 0, 0) };
        page.Children.Add(new TextBlock { Text = "Permissions", FontWeight = FontWeight.SemiBold, FontSize = 13 });
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("82,56,56,56"), RowDefinitions = new RowDefinitions("Auto,28,28,28") };
        void Put(Control c, int row, int column) { Grid.SetRow(c, row); Grid.SetColumn(c, column); grid.Children.Add(c); }
        var titles = new[] { "Read", "Write", "Run" };
        for (var i = 0; i < 3; i++) Put(Muted(titles[i]), 0, i + 1);
        var boxes = new List<(CheckBox Box, uint Bit)>();
        var octal = new TextBox { Width = 70, FontFamily = Dialogs.Dialogs.Mono, MinHeight = 26, Padding = new Thickness(6, 3), FontSize = 12 };
        var text = new TextBlock { FontFamily = Dialogs.Dialogs.Mono, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        var error = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, IsVisible = false }.Res(TextBlock.ForegroundProperty, "SpDanger");
        var setting = false;
        void Show(bool digits)
        {
            setting = true;
            foreach (var (box, bit) in boxes) box.IsChecked = (bits & bit) != 0;
            if (digits) octal.Text = Convert.ToString(bits, 8).PadLeft(3, '0');
            text.Text = new Shellpane.Core.Sftp.FileAttributes { Permissions = bits | (rows[0].Entry.Attributes.Permissions ?? 0) & 0xF000 }.PermissionString;
            setting = false;
        }
        for (var w = 0; w < 3; w++)
        {
            Put(new TextBlock { Text = Who[w], FontSize = 12, VerticalAlignment = VerticalAlignment.Center }, w + 1, 0);
            for (var i = 0; i < 3; i++)
            {
                var bit = 1u << ((2 - w) * 3 + 2 - i);
                var box = new CheckBox { MinWidth = 0, MinHeight = 0, Padding = new Thickness(0) };
                Avalonia.Automation.AutomationProperties.SetName(box, $"{Who[w]}: {titles[i]}");
                box.IsCheckedChanged += (_, _) =>
                {
                    if (setting) return;
                    bits = box.IsChecked == true ? bits | bit : bits & ~bit;
                    Show(true);
                };
                boxes.Add((box, bit));
                Put(box, w + 1, i + 1);
            }
        }
        octal.PropertyChanged += (_, e) =>
        {
            if (setting || e.Property != TextBox.TextProperty) return;
            if (Octal(octal.Text) is not uint typed) return;
            bits = typed;
            Show(false);
        };
        page.Children.Add(grid);
        var apply = new Button { Content = rows.Count == 1 ? "Apply" : $"Apply to {rows.Count} Items", FontSize = 12, Padding = new Thickness(12, 4) };
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        line.Children.Add(octal);
        line.Children.Add(text);
        page.Children.Add(line);
        page.Children.Add(apply);
        page.Children.Add(error);
        apply.Click += async (_, _) =>
        {
            error.IsVisible = false;
            if (Octal(octal.Text) == null) { error.Text = "Use three or four digits from 0 to 7, like 644."; error.IsVisible = true; return; }
            apply.IsEnabled = false;
            var value = bits;
            var failed = new List<string>();
            foreach (var row in rows)
            {
                try
                {
                    await Task.Run(() => session.Client.SetstatAsync(row.Entry.Path, new Shellpane.Core.Sftp.FileAttributes { Permissions = value }));
                    _app.Log.Record(LogOperation.Chmod, row.Entry.Path, message: Convert.ToString(value, 8), favoriteId: session.FavoriteId);
                }
                catch (Exception e)
                {
                    failed.Add($"{row.Name}: {e.Message}");
                    _app.Log.Record(LogOperation.Chmod, row.Entry.Path, LogResult.Failed, e.Message, session.FavoriteId);
                }
            }
            apply.IsEnabled = true;
            if (failed.Count > 0) { error.Text = string.Join("\n", failed.Take(5)); error.IsVisible = true; }
            else pane.Say("Changed the permissions");
            if (pane.Location is Location.Remote still && still.Session == session) await pane.ReloadAsync();
        };
        Show(true);
        return page;
    }

    static uint? Octal(string? text)
    {
        var t = (text ?? "").Trim();
        return t.Length is 3 or 4 && t.All(c => c is >= '0' and <= '7') ? Convert.ToUInt32(t, 8) : null;
    }

    Control Log()
    {
        var page = Page();
        List<LogEntry> entries;
        try { entries = _app.Log.Recent(100); } catch { entries = []; }
        if (entries.Count == 0) { page.Children.Add(Muted("Nothing yet. What Shellpane does with your files and servers is listed here.")); return page; }
        var clear = new Button { Content = "Clear Log", FontSize = 12, Padding = new Thickness(10, 3) };
        clear.Click += (_, _) => { try { _app.Log.Clear(); } catch { } Fill(); };
        page.Children.Add(clear);
        foreach (var e in entries)
        {
            var name = e.Path == null ? "" : LocalOps.Shared.LastComponent(e.Path.Replace('/', Path.DirectorySeparatorChar)) is { Length: > 0 } last ? last : e.Path;
            var item = new StackPanel { Spacing = 1 };
            var title = new TextBlock { Text = $"{Verb(e.Operation)} {name}".Trim(), FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis };
            if (e.Path != null) ToolTip.SetTip(title, e.Path);
            item.Children.Add(title);
            if (!string.IsNullOrEmpty(e.Message))
            {
                var m = Muted(e.Message);
                m.MaxLines = 3;
                if (e.Result == LogResult.Failed) m.Res(TextBlock.ForegroundProperty, "SpDanger");
                item.Children.Add(m);
            }
            item.Children.Add(new TextBlock { Text = Ago(DateTimeOffset.Now - e.At, e.At), FontSize = 11 }.Res(TextBlock.ForegroundProperty, "SpTextMuted"));
            page.Children.Add(item);
        }
        return page;
    }

    internal static string Verb(LogOperation o) => o switch
    {
        LogOperation.Connect => "Connected to", LogOperation.Disconnect => "Disconnected from", LogOperation.Upload => "Uploaded", LogOperation.Download => "Downloaded",
        LogOperation.Copy => "Copied", LogOperation.Move => "Moved", LogOperation.Rename => "Renamed", LogOperation.Mkdir => "Made the folder", LogOperation.Delete => "Deleted",
        LogOperation.Chmod => "Changed permissions of", LogOperation.Sync => "Synced", _ => "Saved back",
    };

    static string Ago(TimeSpan t, DateTimeOffset at) => t.TotalSeconds < 60 ? "just now" : t.TotalMinutes < 60 ? $"{(int)t.TotalMinutes} min ago"
        : t.TotalHours < 24 ? $"{(int)t.TotalHours} h ago" : at.ToLocalTime().ToString("g");
}
