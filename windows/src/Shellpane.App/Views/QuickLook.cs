using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Shellpane.App.Dialogs;
using Shellpane.App.Services;
using Shellpane.App.Theme;
using Shellpane.Core.Sftp;

namespace Shellpane.App.Views;

/// <summary>
/// A look at a file without opening it (Space, or F3 with commander keys): pictures, text, and Windows' own preview picture
/// for documents and videos. The arrows go to the file before or after; the same key, or Esc, closes it. A server's file is
/// downloaded to a private folder first, which is emptied at the next launch.
/// </summary>
sealed class QuickLook : Window
{
    /// <summary>Larger files on a server aren't fetched just for a look.</summary>
    public const ulong MostToFetch = 200_000_000;
    const int MostText = 1_000_000;

    readonly PaneView _pane;
    readonly ContentControl _content = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    readonly TextBlock _name = new() { FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock _facts = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0) }.Res(TextBlock.ForegroundProperty, "SpTextMuted");
    CancellationTokenSource? _loading;
    FileRow? _row;

    public QuickLook(PaneView pane)
    {
        _pane = pane;
        Title = "Quick Look";
        Width = 820;
        Height = 620;
        MinWidth = 360;
        MinHeight = 240;
        ShowInTaskbar = false;
        Icon = DialogWindow.MainIcon;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        this.Res(BackgroundProperty, "SpBg");
        var open = new Button { Content = "Open", FontSize = 12, Padding = new Thickness(12, 4), Focusable = false };
        open.Click += (_, _) => { Close(); _ = _pane.OpenSelectionAsync(); };
        var bar = new DockPanel { Margin = new Thickness(12, 8), LastChildFill = true };
        DockPanel.SetDock(open, Dock.Right);
        DockPanel.SetDock(_facts, Dock.Right);
        bar.Children.Add(open);
        bar.Children.Add(_facts);
        bar.Children.Add(_name);
        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        root.Children.Add(bar);
        root.Children.Add(_content);
        Content = root;
        Focusable = true;
        Opened += (_, _) => Focus();  // the keys are for this window now
        AddHandler(KeyDownEvent, OnKey, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        Closed += (_, _) => { _loading?.Cancel(); (_content.Content as Image)?.ClearValue(Image.SourceProperty); };
        Show(pane.CurrentRow);
    }

    /// <summary>What's on show (for tests).</summary>
    internal Control? Shown => _content.Content as Control;

    void OnKey(object? sender, KeyEventArgs e)
    {
        var inText = e.Source is TextBox && e.Key is Key.Up or Key.Down or Key.Left or Key.Right && e.KeyModifiers != KeyModifiers.None;
        if (inText) return;
        switch (e.Key)
        {
            case Key.Escape or Key.Space or Key.F3: Close(); break;
            case Key.Enter: Close(); _ = _pane.OpenSelectionAsync(); break;
            case Key.Down or Key.Right when e.KeyModifiers == KeyModifiers.None: Step(1); break;
            case Key.Up or Key.Left when e.KeyModifiers == KeyModifiers.None: Step(-1); break;
            default: return;
        }
        e.Handled = true;
    }

    void Step(int by)
    {
        if (_pane.StepSelection(by) is { } next) Show(next);
    }

    public void Show(FileRow? row)
    {
        if (row == null || row == _row) return;
        _row = row;
        _loading?.Cancel();
        var stop = _loading = new CancellationTokenSource();
        Title = row.Name;
        _name.Text = row.Name;
        _facts.Text = string.Join(" · ", new[] { row.TypeText, row.SizeText, row.ModifiedText }.Where(s => s.Length > 0));
        _ = LoadAsync(row, stop.Token);
    }

    static TextBlock Words(string text) => new TextBlock { Text = text, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(30) }.Res(TextBlock.ForegroundProperty, "SpTextMuted");

    static readonly HashSet<string> Pictures = new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".ico" };

    async Task LoadAsync(FileRow row, CancellationToken stop)
    {
        try
        {
            string? path = row.IsDirectory || row.IsDrive ? null : row.Entry.Path;
            if (path != null && _pane.Location is Location.Remote r)
            {
                if ((row.Entry.Attributes.Size ?? 0) > MostToFetch) { _content.Content = Card(row, null, "Too large to fetch from the server for a look. Copy it to this PC to open it."); return; }
                _content.Content = Words($"Fetching {row.Name}…");
                path = await PreviewCache.FetchAsync(r.Session, row.Entry);
                if (stop.IsCancellationRequested) return;
            }
            if (path == null) { _content.Content = Card(row, null, ""); return; }
            if (Pictures.Contains(Path.GetExtension(row.Name)))
            {
                var picture = await Task.Run(() =>
                {
                    try { using var file = File.OpenRead(path); return Bitmap.DecodeToWidth(file, 2400); } catch { return null; }
                });
                if (stop.IsCancellationRequested) return;
                if (picture != null) { _content.Content = new Image { Source = picture, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, Margin = new Thickness(12) }; return; }
            }
            var text = await Task.Run(() => ReadText(path));
            if (stop.IsCancellationRequested) return;
            if (text != null)
            {
                _content.Content = new TextBox
                {
                    Text = text, IsReadOnly = true, AcceptsReturn = true, FontFamily = Dialogs.Dialogs.Mono, FontSize = 13, BorderThickness = new Thickness(0),
                    TextWrapping = TextWrapping.NoWrap, Padding = new Thickness(14, 8), CaretBrush = Brushes.Transparent,
                };
                return;
            }
            var shell = await ShellIcons.PreviewAsync(path, 768);
            if (!stop.IsCancellationRequested) _content.Content = Card(row, shell, "");
        }
        catch (Exception e) { if (!stop.IsCancellationRequested) _content.Content = Words(e.Message); }
    }

    static Control Card(FileRow row, Bitmap? picture, string note)
    {
        var stack = new StackPanel { Spacing = 10, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        if (picture != null) return new Image { Source = picture, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, Margin = new Thickness(12) };
        stack.Children.Add(Icons.Image(row.ShellIcon, row.IsDirectory ? Icons.Folder : Icons.File, 72, row.IconBrushKey));
        stack.Children.Add(new TextBlock { Text = row.Name, FontSize = 16, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center });
        if (note.Length > 0) { var words = Words(note); words.Margin = default; stack.Children.Add(words); }
        return stack;
    }

    /// <summary>The start of a text file; null when it isn't text.</summary>
    static string? ReadText(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[(int)Math.Min(file.Length, MostText)];
        var read = file.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        var span = bytes.AsSpan(0, read);
        if (span.StartsWith("%PDF"u8)) return null;
        var utf16 = read >= 2 && (span[0] == 0xFF && span[1] == 0xFE || span[0] == 0xFE && span[1] == 0xFF);
        if (!utf16 && span.IndexOf((byte)0) >= 0) return null;
        using var reader = new StreamReader(new MemoryStream(bytes, 0, read), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var text = reader.ReadToEnd();
        return file.Length > read ? text + $"\n\n… and {Format.Size((ulong)(file.Length - read))} more" : text;
    }
}

/// <summary>Files fetched from servers to look at. A file that hasn't changed isn't fetched twice.</summary>
static class PreviewCache
{
    static readonly string Root = Path.Combine(Path.GetTempPath(), "Shellpane", "view");
    static readonly Dictionary<string, Task<string>> Fetching = new();

    public static async Task<string> FetchAsync(RemoteSession session, FileEntry entry)
    {
        var id = $"{session.Target.DisplayName}:{session.Target.Port}|{entry.Path}|{entry.Attributes.Size}|{entry.Attributes.ModificationTime}";
        var folder = Path.Combine(Root, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(id)))[..20]);
        var local = Path.Combine(folder, Core.Transfer.FileNames.LocalSafe(entry.Name));
        if (File.Exists(local)) return local;
        if (Fetching.TryGetValue(id, out var already)) return await already;
        var fetch = Task.Run(async () =>
        {
            Directory.CreateDirectory(folder);
            var part = local + ".part";
            await session.Client.DownloadAsync(entry.Path, part);
            File.Move(part, local, overwrite: true);
            File.SetAttributes(local, System.IO.FileAttributes.ReadOnly);
            return local;
        });
        Fetching[id] = fetch;
        try { return await fetch; } finally { Fetching.Remove(id); }
    }

    /// <summary>At launch: what was fetched on earlier days goes. Only this folder, which only Shellpane writes to.</summary>
    public static void Clean()
    {
        try
        {
            if (!Directory.Exists(Root)) return;
            foreach (var folder in new DirectoryInfo(Root).EnumerateDirectories().Where(d => d.LastWriteTimeUtc < DateTime.UtcNow.AddHours(-12)))
            {
                foreach (var file in folder.EnumerateFiles()) { try { file.Attributes = System.IO.FileAttributes.Normal; } catch { } }
                try { folder.Delete(recursive: true); } catch { }  // still open somewhere: next time
            }
        }
        catch { }
    }
}
