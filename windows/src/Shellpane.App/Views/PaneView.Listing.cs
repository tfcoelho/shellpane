using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Shellpane.App.Services;
using Shellpane.App.Theme;
using Shellpane.Core.Sftp;
using Shellpane.Core.Transfer;

namespace Shellpane.App.Views;

/// <summary>Reading a folder and showing it: rows, folders opened in place, the status bar, and what a pane says when there's nothing to list.</summary>
public sealed partial class PaneView
{
    readonly TextBlock _statusRight = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
    /// <summary>"Loading…" and "This folder is empty": words over the list that let clicks and drops through.</summary>
    readonly TextBlock _note = new() { IsVisible = false, IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock _overlayTitle = new() { FontSize = 15, FontWeight = FontWeight.SemiBold, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 380, IsVisible = false };
    readonly Border _startHost = new() { IsVisible = false };
    (Location Location, string Path)? _shown;

    public async Task ReloadAsync()
    {
        _loading?.Cancel();
        var cts = _loading = new CancellationTokenSource();
        var tab = Tab;
        LeaveClosedServer(tab);
        var keep = SelectedRows().Select(r => r.Entry.Path).ToHashSet();
        RenderTabs();
        ShowPath();
        UpdateNavButtons();
        ShowStartPage();
        _host.PaneChanged(this);
        if (tab.Location is Location.Start)
        {
            _all = [];
            _rows.Clear();
            _shown = null;
            HideOverlay();
            Note(null);
            UpdateStatus();
            return;
        }
        if (_search is { } search)
        {
            // Reloading search results (after a rename, delete or copy) searches again.
            await RunSearchAsync(search.Query);
            return;
        }
        if (tab.Location is Location.Remote dead && !dead.Session.IsAlive)
        {
            await LostAsync(dead.Session);
            return;
        }
        var again = _shown == (tab.Location, tab.Path);
        using var slow = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
        if (!again) _ = SayLoadingAsync(slow.Token);
        try
        {
            var renamed = false;
            var ops = tab.Location.Ops;
            var openPaths = tab.Open.Keys.ToList();
            var opened = new Dictionary<string, List<FileEntry>>();
            var entries = await ((_firstListed ? null : Warmup.Listing(tab.Location, tab.Path)) ?? Task.Run(async () =>
            {
                // All that can be done before the UI thread is needed: read, sort, and ask Windows for icons and type names.
                var inner = openPaths.Select(async p =>
                {
                    try { return (Path: p, Entries: (List<FileEntry>?)await ListedAsync(ops, p)); }
                    catch { return (Path: p, Entries: null); }  // gone, or not ours to read any more: it closes
                }).ToList();
                var listed = await ListedAsync(ops, tab.Path);
                foreach (var (path, found) in await Task.WhenAll(inner)) if (found != null) opened[path] = found;
                if (!cts.IsCancellationRequested && !tab.Location.IsRemote) renamed = DriveNames.Learn(tab.Path);
                return listed;
            }));
            slow.Cancel();
            if (cts.IsCancellationRequested) return;
            tab.Open = opened;
            tab.Restored = false;
            _all = entries;
            _shown = (tab.Location, tab.Path);
            if (renamed) RenderCrumbs();  // the drive's name is known now
            HideOverlay();
            if (!_firstListed) StartupTrace.Mark($"pane listed {entries.Count} items in {tab.Path}");
            // Something else may have been selected while the folder was being read.
            Fill(again ? SelectedRows().Select(r => r.Entry.Path).ToHashSet() : keep);
            if (!again) _columns?.PaneMoved();
            else _columns?.Refresh();
            if (!_firstListed) { StartupTrace.Mark("pane filled"); _firstListed = true; }
            _ = ShowFreeSpaceAsync(tab);
        }
        catch (Exception e) when (!cts.IsCancellationRequested)
        {
            slow.Cancel();
            _all = [];
            _rows.Clear();
            _shown = null;
            Note(null);
            if (e is SftpConnectionClosedException && tab.Location is Location.Remote r) { await LostAsync(r.Session); return; }
            if (tab.Restored && !tab.Location.IsRemote)
            {
                // Remembered from last time and gone since: the home folder instead of an error.
                tab.Restored = false;
                tab.Path = HomeFolder;
                await ReloadAsync();
                return;
            }
            var denied = e is UnauthorizedAccessException || e.Message.Contains("ermission denied", StringComparison.Ordinal);
            ShowOverlay(e.Message, "Try Again", () => _ = ReloadAsync(), denied ? "No access" : "Couldn't open this folder");
        }
        catch when (cts.IsCancellationRequested) { return; }  // the pane has gone somewhere else meanwhile
        UpdateStatus();
    }

    static readonly string HomeFolder = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    static async Task<List<FileEntry>> ListedAsync(IFileSystemOps ops, string path)
    {
        var listed = await ops.ListAsync(path).ConfigureAwait(false);
        listed.Sort(RowComparer.Listed);
        await ShellIcons.PrepareAsync(listed).ConfigureAwait(false);
        return listed;
    }

    async Task SayLoadingAsync(CancellationToken stop)
    {
        try { await Task.Delay(300, stop); } catch (OperationCanceledException) { return; }
        if (stop.IsCancellationRequested) return;
        _rows.Clear();
        HideOverlay();
        Note("Loading…");
    }

    void Note(string? text)
    {
        _note.Text = text;
        _note.IsVisible = text != null;
    }

    void Fill(ICollection<string>? keepSelected = null)
    {
        var isDrives = IsThisPCRoot;
        var rows = new List<FileRow>(_all.Count);
        Add(_all, null);
        if (_search != null) rows.Sort((a, b) => RowComparer.ByFolder.Compare(a, b));
        _filling = true;  // one status update at the end, not one per row selected
        try
        {
            _rows.ReplaceAll(rows);
            var name = Tab.SelectedName;
            if (keepSelected is { Count: > 0 } || name != null)
            {
                var again = _rows.Where(r => keepSelected?.Contains(r.Entry.Path) == true || (name != null && r.Depth == 0 && r.Name == name)).ToList();
                if (again.Count > 0)
                {
                    _grid.SelectedItems.Clear();
                    foreach (var r in again) _grid.SelectedItems.Add(r);
                    if (again.Any(r => r.Depth == 0 && r.Name == name)) Tab.SelectedName = null;  // selected now: what's picked next counts
                    Reveal(again[0]);
                }
            }
        }
        finally { _filling = false; }
        Note(_rows.Count == 0 && _search == null && _viewMode != ViewMode.Columns
            ? (Tab.Filter.Length > 0 && _all.Count > 0 ? "Nothing here matches the filter" : "This folder is empty") : null);
        _icons?.RowsChanged();
        SelectionMoved();

        void Add(List<FileEntry> entries, FileRow? parent)
        {
            var showHidden = App.ShowHidden;
            var filter = Tab.Filter;
            foreach (var e in entries)
            {
                if (_search == null && !showHidden && e.IsHidden && !isDrives) continue;
                if (filter.Length > 0 && !e.Name.Contains(filter, StringComparison.CurrentCultureIgnoreCase)) continue;
                var row = MakeRow(e, isDrives, parent);
                rows.Add(row);
                if (!row.CanOpenInPlace || !Tab.Open.TryGetValue(e.Path, out var inside)) continue;
                row.IsOpenInPlace = true;
                Add(inside, row);
            }
        }
    }

    bool _filling;

    FileRow MakeRow(FileEntry e, bool isDrive = false, FileRow? parent = null)
    {
        var folder = _search != null && _search.Folders.TryGetValue(e.Path, out var f) ? f : "";
        if (_search != null)
        {
            folder = folder.Length == 0 ? "(here)" : Location.IsRemote ? folder : folder.Replace('/', Path.DirectorySeparatorChar);
        }
        return new FileRow(e, isDrive, Location.IsRemote)
        {
            Folder = folder, Parent = parent, Descending = IsDescending,
            CanOpenInPlace = e.IsDirectory && !isDrive && _search == null && _viewMode == ViewMode.List,
        };
    }

    // Folders opened in place (▸ in the list, or →)

    public async Task OpenInPlaceAsync(FileRow row)
    {
        if (!row.CanOpenInPlace || row.IsOpenInPlace) return;
        var tab = Tab;
        var ops = Location.Ops;
        try
        {
            var inside = await Task.Run(() => ListedAsync(ops, row.Entry.Path));
            if (tab != Tab) return;
            tab.Open[row.Entry.Path] = inside;
            Fill(SelectedRows().Select(r => r.Entry.Path).ToHashSet());
        }
        catch (Exception e) { Say($"Couldn't open “{row.Name}”: {e.Message}"); }
    }

    /// <summary>Closes a folder opened in place, and any opened inside it. A selection inside it moves to the folder.</summary>
    public void CloseInPlace(FileRow row)
    {
        if (!row.IsOpenInPlace) return;
        var inside = row.Entry.Path.TrimEnd('/', '\\') + (Location.IsRemote ? '/' : Path.DirectorySeparatorChar);
        foreach (var path in Tab.Open.Keys.Where(p => p == row.Entry.Path || p.StartsWith(inside, StringComparison.Ordinal)).ToList()) Tab.Open.Remove(path);
        Fill(SelectedRows().Select(r => r.Entry.Path.StartsWith(inside, StringComparison.Ordinal) ? row.Entry.Path : r.Entry.Path).ToHashSet());
    }

    public void ToggleInPlace(FileRow row)
    {
        if (row.IsOpenInPlace) CloseInPlace(row); else _ = OpenInPlaceAsync(row);
    }

    /// <summary>← in the list: closes the folder, or goes to the folder this item is in.</summary>
    bool StepOut()
    {
        if (CurrentRow is not { } row || _viewMode != ViewMode.List) return false;
        if (row.IsOpenInPlace) { CloseInPlace(row); return true; }
        if (row.Parent == null) return false;
        _grid.SelectedItem = row.Parent;
        Reveal(row.Parent);
        return true;
    }

    /// <summary>→ in the list: opens the folder in place, or goes to the first item in it.</summary>
    bool StepIn()
    {
        if (CurrentRow is not { CanOpenInPlace: true } row || _viewMode != ViewMode.List) return false;
        if (!row.IsOpenInPlace) { _ = OpenInPlaceAsync(row); return true; }
        var view = ViewRows();
        var next = view.ElementAtOrDefault(view.IndexOf(row) + 1);
        if (next?.Parent != row) return true;
        _grid.SelectedItem = next;
        Reveal(next);
        return true;
    }

    bool IsDescending() => _grid.CollectionView?.SortDescriptions.FirstOrDefault()?.Direction == System.ComponentModel.ListSortDirection.Descending;

    // Words over the list

    void ShowOverlay(string text, string? button = null, Action? action = null, string? title = null)
    {
        Note(null);
        _overlayTitle.IsVisible = title != null;
        _overlayTitle.Text = title;
        _overlayText.Text = text;
        _overlayButton.IsVisible = button != null;
        _overlayButton.Content = button;
        _overlayButton.Click -= OverlayClick;
        _overlayAction = action;
        _overlayButton.Click += OverlayClick;
        _overlay.IsVisible = true;
    }

    Action? _overlayAction;
    void OverlayClick(object? s, RoutedEventArgs e) => _overlayAction?.Invoke();

    void HideOverlay() => _overlay.IsVisible = false;

    // A server that isn't connected

    /// <summary>Disconnected on purpose: a tab that was on that server goes to the home folder.</summary>
    static void LeaveClosedServer(PaneTab tab)
    {
        if (tab.Location is not Location.Remote { Session: { IsAlive: false, ClosedOnPurpose: true } }) return;
        tab.Location = Location.ThisPC;
        tab.Path = HomeFolder;
        tab.Open = new();
    }

    /// <summary>The connection has gone: reopened quietly the first time, then the pane asks.</summary>
    async Task LostAsync(RemoteSession session)
    {
        // Every pane on it waits for the same attempt.
        if (session.Pending is not { IsCompleted: false } && session is { ClosedOnPurpose: false, IsRemembered: false, TriedAgain: false, Reopen: not null })
            session.Pending = session.Reopen();
        if (session.Pending is { IsCompleted: false } pending)
        {
            ShowOverlay($"The connection to {session.Label} dropped. Reconnecting…");
            try
            {
                var fresh = await pending;
                _host.Reconnected(session, fresh);
                Say($"Reconnected to {fresh.Label}");
                return;
            }
            catch { session.TriedAgain = true; }  // the pane says why below
        }
        if (Tab.Location is Location.Remote r && r.Session == session) ShowDisconnected(session);
        else if (Tab.Location is Location.Remote { Session.IsAlive: true }) await ReloadAsync();  // another pane got it back meanwhile
    }

    void ShowDisconnected(RemoteSession session)
    {
        _all = [];
        _rows.Clear();
        _shown = null;
        void Reconnect() => _ = ReconnectAsync(session);
        if (session.IsRemembered)
        {
            ShowOverlay($"This pane was at {CurrentPath} on {session.Target.DisplayName} last time.", $"Reconnect to {session.Label}", Reconnect, session.Label);
            UpdateStatus();
            return;
        }
        var why = Shellpane.Core.Ssh.SshConnection.FailureFor(session.Client, session.Target.Host).Message;
        ShowOverlay(why, $"Reconnect to {session.Label}", Reconnect, $"The connection to {session.Label} closed");
        UpdateStatus();
    }

    public void ShowConnecting(string label) => ShowOverlay($"Connecting to {label}…");

    public void ClearConnecting()
    {
        if (_overlayText.Text?.StartsWith("Connecting") == true) HideOverlay();
    }

    async Task ReconnectAsync(RemoteSession session)
    {
        if (session.Reopen == null) return;
        ShowConnecting(session.Label);
        try
        {
            session.Pending = session.Reopen();
            _host.Reconnected(session, await session.Pending);
        }
        catch (Exception e)
        {
            ShowDisconnected(session);
            await ConnectionManager.ShowFailureAsync(session.Label, e);
        }
    }

    /// <summary>Tabs on a session that was replaced (reconnected here or in another pane) move to the new one.</summary>
    public void Rebind(RemoteSession old, RemoteSession fresh)
    {
        var there = new Location.Remote(fresh);
        var here = Location is Location.Remote now && now.Session == old;
        bool Was(Location l) => l is Location.Remote r && r.Session == old;
        foreach (var t in _tabs)
        {
            foreach (var stack in new[] { t.Back, t.Forward })
            {
                var visits = stack.Reverse().Select(v => Was(v.Location) ? v with { Location = there } : v).ToList();
                stack.Clear();
                foreach (var v in visits) stack.Push(v);
            }
            if (Was(t.Location)) t.Location = there;
        }
        if (here) _ = ReloadAsync();
    }

    public bool Shows(RemoteSession s) => _tabs.Any(t => t.Location is Location.Remote r && r.Session == s);

    // Status bar

    DispatcherTimer? _messageEnds;
    string? _message;

    /// <summary>A short message in the status bar for a few seconds: "Copied the path", "Added to Favorites".</summary>
    public void Say(string message)
    {
        _message = message;
        _messageEnds ??= new DispatcherTimer(TimeSpan.FromSeconds(6), DispatcherPriority.Background, (_, _) =>
        {
            _messageEnds!.Stop();
            _message = null;
            UpdateStatus();
        });
        _messageEnds.Stop();
        _messageEnds.Start();
        UpdateStatus();
    }

    /// <summary>What the status bar says now.</summary>
    public string StatusText => _status.Text ?? "";

    void SelectionMoved()
    {
        if (_filling) return;
        UpdateStatus();
        _icons?.InvalidateVisual();
        _look?.Show(CurrentRow);  // Quick Look follows
        _host.SelectionChanged(this);
    }

    void UpdateStatus()
    {
        if (_filling) return;
        if (_message != null) { _status.Text = _message; return; }
        if (IsStartPage) { _status.Text = "Choose a place to open here"; _statusRight.Text = ""; return; }
        var count = _rows.Count;
        var marked = _rows.Where(r => r.IsMarked).ToList();
        if (_search is { } s)
        {
            var found = $"{count} found for “{s.Query}”";
            _status.Text = s.Running
                ? $"Searching… {found}" + (s.Progress.Length > 0 ? $" · in {(Location.IsRemote ? s.Progress : s.Progress.Replace('/', Path.DirectorySeparatorChar))}" : "")
                : found + (s.Summary is { } sum ? $" in {sum.FoldersSearched} folder{(sum.FoldersSearched == 1 ? "" : "s")}" +
                    (sum.Truncated ? " (stopped at the first 5,000)" : "") +
                    (sum.Unreadable.Count > 0 ? $" · {sum.Unreadable.Count} couldn't be read" : "") : "") + " · Esc to go back";
            return;
        }
        // Explorer's status bar: "7 items    2 items selected  1.2 MB".
        var here = _rows.Count(r => r.Depth == 0);
        var text = Tab.Filter.Length > 0 ? $"Showing {here} of {_all.Count(e => App.ShowHidden || !e.IsHidden)} · filter “{Tab.Filter}”" : $"{here} item{(here == 1 ? "" : "s")}";
        var chosen = marked.Count > 0 ? marked : SelectedRows();
        if (chosen.Count > 0 && !IsThisPCRoot)
        {
            var files = chosen.Where(r => !r.IsDirectory).ToList();
            text += $"     {chosen.Count} item{(chosen.Count == 1 ? "" : "s")} {(marked.Count > 0 ? "marked" : "selected")}";
            if (files.Count > 0) text += $"  {Format.Size(files.Aggregate(0UL, (a, r) => a + (r.Entry.Attributes.Size ?? 0)))}";
        }
        _status.Text = text;
        if (Location is Location.Remote r) _statusRight.Text = $"SFTP · {r.Session.Target.DisplayName}";
    }

    /// <summary>"120 GB available", at the right of the status bar, for a folder on this PC.</summary>
    async Task ShowFreeSpaceAsync(PaneTab tab)
    {
        if (tab.Location.IsRemote) return;
        var path = tab.Path;
        var free = await Task.Run(() =>
        {
            try { return Path.GetPathRoot(path) is { Length: > 0 } root ? new DriveInfo(root).AvailableFreeSpace : -1L; }
            catch { return -1L; }  // a network share without a letter: Windows doesn't say
        });
        if (tab == Tab && path == tab.Path && !tab.Location.IsRemote) _statusRight.Text = free >= 0 ? $"{Format.Size((ulong)free)} available" : "";
    }

    // The start page

    void ShowStartPage()
    {
        var show = IsStartPage;
        _startHost.IsVisible = show;
        if (show) _startHost.Child ??= new StartPage(App, _host as ISidebarHost, () => _host.PaneActivated(this));
        else _startHost.Child = null;
        _copyPathButton.IsVisible = _starButton.IsVisible = !show;
    }
}
