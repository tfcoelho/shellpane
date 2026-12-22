using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Shellpane.App.Services;
using Shellpane.App.Theme;
using Shellpane.Core.Storage;
using Shellpane.Core.Transfer;

namespace Shellpane.App.Dialogs;

/// <summary>Compare two folders (each on this PC or a server), see what would change, untick what you don't want, run it.</summary>
public sealed class SyncWindow : Window
{
    readonly AppServices _app;
    readonly Location _left, _right;
    static readonly string[] FilterTitles = ["Changes", "Conflicts", "Unchanged", "All"];
    readonly TextBox _leftPath = new() { FontFamily = Dialogs.Mono }, _rightPath = new() { FontFamily = Dialogs.Mono };
    readonly ComboBox _direction = new() { ItemsSource = new[] { "Left → Right", "Right → Left", "Both ways" }, SelectedIndex = 0 };
    readonly ComboBox _updateBy = new() { ItemsSource = new[] { "Newer date", "Different size", "Newer date or different size", "Never (only add)" }, SelectedIndex = 0 };
    readonly CheckBox _subfolders = new() { Content = "Include subfolders", IsChecked = true };
    readonly CheckBox _hidden = new() { Content = "Include hidden files" };
    readonly CheckBox _addMissing = new() { Content = "Add missing items", IsChecked = true };
    readonly CheckBox _skipEmpty = new() { Content = "Skip empty folders" };
    readonly CheckBox _deleteOrphans = new() { Content = "Delete items not in the source" };
    readonly TextBox _excludes = new() { Watermark = "*.log, node_modules, cache/*" };
    readonly NumericUpDown _offset = new() { Value = 0, Increment = 3600, FormatString = "0", Width = 140, HorizontalAlignment = HorizontalAlignment.Left };
    readonly Views.RowCollection<SyncRow> _rows = [];
    readonly TextBlock _summary = new() { TextWrapping = TextWrapping.Wrap };
    readonly ProgressBar _progress = new() { IsIndeterminate = true, IsVisible = false, Height = 4, MinHeight = 4 };
    readonly Button _compare = new() { Content = "Compare" };
    readonly Button _run = new() { Content = "Sync", IsEnabled = false, Classes = { "accent" } };
    readonly Button _stop = new() { Content = "Stop", IsVisible = false };
    /// <summary>Which rows are listed; the other choice is always one click away.</summary>
    readonly RadioButton[] _filters = [.. FilterTitles.Select(t => new RadioButton { Content = t, GroupName = "sync-filter", FontSize = 12 })];
    readonly StackPanel _filterBar = new() { Orientation = Orientation.Horizontal, Spacing = 14, IsVisible = false };
    readonly TextBlock _nothing = new TextBlock { FontSize = 15, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, IsHitTestVisible = false }.Res(TextBlock.ForegroundProperty, "SpTextMuted");
    List<SyncRow> _all = [];
    SyncPlan? _plan;
    int _filter;
    bool _loaded;
    CancellationTokenSource? _work;
    readonly Synclet? _synclet;

    /// <summary>Something was synced between these two places.</summary>
    public event Action<Location, Location>? Synced;

    public SyncWindow(AppServices app, Location left, string leftPath, Location right, string rightPath, Synclet? synclet)
    {
        _app = app;
        _left = left;
        _right = right;
        _synclet = synclet;
        Title = synclet?.Name ?? "Sync Folders";
        Width = 1040;
        Height = 720;
        Icon = DialogWindow.MainIcon;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        _leftPath.Text = leftPath;
        _rightPath.Text = rightPath;
        if (synclet != null) Load(synclet.Options);
        this.Res(BackgroundProperty, "SpBg");

        var sides = new Grid { ColumnDefinitions = new ColumnDefinitions("*,12,*") };
        var l = Dialogs.Field($"Left · {left.Title}", _leftPath);
        var r = Dialogs.Field($"Right · {right.Title}", _rightPath);
        Grid.SetColumn(r, 2);
        sides.Children.Add(l);
        sides.Children.Add(r);

        var options = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var c in new Control[] { Dialogs.Field("Direction", _direction), Dialogs.Field("Update when", _updateBy), Dialogs.Field("Right side's clock offset (seconds)", _offset) })
        {
            c.Margin = new Thickness(0, 0, 16, 8);
            options.Children.Add(c);
        }
        var checks = new WrapPanel();
        foreach (var c in new[] { _subfolders, _hidden, _addMissing, _skipEmpty, _deleteOrphans })
        {
            c.Margin = new Thickness(0, 0, 16, 0);
            checks.Children.Add(c);
        }

        var grid = new DataGrid
        {
            AutoGenerateColumns = false, ItemsSource = _rows, IsReadOnly = false, CanUserSortColumns = true,
            GridLinesVisibility = DataGridGridLinesVisibility.None, HeadersVisibility = DataGridHeadersVisibility.Column,
        };
        // A real checkbox (DataGridCheckBoxColumn only reacts in edit mode): one click ticks or unticks.
        grid.Columns.Add(new DataGridTemplateColumn
        {
            Header = "", Width = new DataGridLength(44),
            CellTemplate = new FuncDataTemplate<SyncRow>((_, _) =>
            {
                var box = new CheckBox { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
                box.Bind(IsVisibleProperty, new Binding(nameof(SyncRow.IsChange)));
                box.Bind(ToggleButton.IsCheckedProperty, new Binding(nameof(SyncRow.Included)) { Mode = BindingMode.TwoWay });
                box.IsCheckedChanged += (_, _) => UpdateSummarySoon();
                return box;
            }),
        });
        grid.Columns.Add(new DataGridTextColumn { Header = "Action", Binding = new Binding(nameof(SyncRow.ActionText)), IsReadOnly = true, Width = new DataGridLength(170) });
        grid.Columns.Add(new DataGridTextColumn { Header = "Item", Binding = new Binding(nameof(SyncRow.Path)), IsReadOnly = true, Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        grid.Columns.Add(new DataGridTextColumn { Header = "Why", Binding = new Binding(nameof(SyncRow.Why)), IsReadOnly = true, Width = new DataGridLength(150) });
        grid.Columns.Add(new DataGridTextColumn { Header = "Left", Binding = new Binding(nameof(SyncRow.Left)), IsReadOnly = true, Width = new DataGridLength(230), CustomSortComparer = SyncRow.By(r => r.Item.Left) });
        grid.Columns.Add(new DataGridTextColumn { Header = "Right", Binding = new Binding(nameof(SyncRow.Right)), IsReadOnly = true, Width = new DataGridLength(230), CustomSortComparer = SyncRow.By(r => r.Item.Right) });

        _compare.Click += async (_, _) => await CompareAsync();
        _run.Click += async (_, _) => await RunAsync();
        _stop.Click += (_, _) => _work?.Cancel();
        foreach (var f in _filters)
        {
            _filterBar.Children.Add(f);
            f.IsCheckedChanged += (_, _) =>
            {
                if (f.IsChecked != true) return;
                _filter = Array.IndexOf(_filters, f);  // the one before is still ticked at this point
                ShowRows();
            };
        }
        var save = new Button { Content = synclet == null ? "Save as Sync…" : "Save Changes" };
        save.Click += async (_, _) => await SaveAsync();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(save);
        buttons.Children.Add(_compare);
        buttons.Children.Add(_run);
        buttons.Children.Add(_stop);

        var top = new StackPanel { Spacing = 10 };
        top.Children.Add(sides);
        top.Children.Add(options);
        top.Children.Add(checks);
        top.Children.Add(Dialogs.Field("Leave out (patterns, comma-separated)", _excludes));
        top.Children.Add(_progress);
        top.Children.Add(_filterBar);
        var bottom = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(buttons, Dock.Right);
        bottom.Children.Add(buttons);
        bottom.Children.Add(_summary);

        var root = new DockPanel { Margin = new Thickness(16) };
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        top.Margin = new Thickness(0, 0, 0, 10);
        root.Children.Add(top);
        root.Children.Add(bottom);
        var list = new Grid();
        list.Children.Add(grid);
        list.Children.Add(_nothing);
        _nothing.Text = "Compare the two folders\nNothing changes until you've seen the list and pressed Sync.";
        root.Children.Add(new Border { Child = list, BorderThickness = new Thickness(1) }.Res(Border.BorderBrushProperty, "SpBorder"));
        Content = root;
        // Another folder or option makes what was compared out of date.
        foreach (var box in new[] { _leftPath, _rightPath, _excludes }) box.TextChanged += (_, _) => OptionsChanged();
        foreach (var box in new[] { _direction, _updateBy }) box.SelectionChanged += (_, _) => OptionsChanged();
        foreach (var box in new[] { _subfolders, _hidden, _addMissing, _skipEmpty, _deleteOrphans }) box.IsCheckedChanged += (_, _) => OptionsChanged();
        _offset.ValueChanged += (_, _) => OptionsChanged();
        // Text boxes also say they've changed when they first show what's in them.
        Opened += (_, _) => Dispatcher.UIThread.Post(() => _loaded = true, DispatcherPriority.Background);
        ToolTip.SetTip(_deleteOrphans, "Two-way sync can't tell a deletion from a new file, so it never deletes.");
        _direction.SelectionChanged += (_, _) => { if (_direction.SelectedIndex == 2) _deleteOrphans.IsChecked = false; _deleteOrphans.IsEnabled = _direction.SelectedIndex != 2; };
        Closed += (_, _) => _work?.Cancel();
    }

    void Load(SyncOptions o)
    {
        _direction.SelectedIndex = (int)o.Direction;
        _updateBy.SelectedIndex = (int)o.UpdateBy;
        _subfolders.IsChecked = o.Subfolders;
        _hidden.IsChecked = o.IncludeHidden;
        _addMissing.IsChecked = o.AddMissing;
        _skipEmpty.IsChecked = o.SkipEmptyFolders;
        _deleteOrphans.IsChecked = o.DeleteOrphans;
        _offset.Value = o.TimeOffset;
        _excludes.Text = string.Join(", ", o.Excludes);
    }

    SyncOptions Options() => new()
    {
        Direction = (SyncDirection)Math.Max(0, _direction.SelectedIndex),
        UpdateBy = (SyncUpdateBy)Math.Max(0, _updateBy.SelectedIndex),
        Subfolders = _subfolders.IsChecked == true,
        IncludeHidden = _hidden.IsChecked == true,
        AddMissing = _addMissing.IsChecked == true,
        SkipEmptyFolders = _skipEmpty.IsChecked == true,
        DeleteOrphans = _deleteOrphans.IsChecked == true && _direction.SelectedIndex != 2,
        TimeOffset = (int)(_offset.Value ?? 0),
        Excludes = (_excludes.Text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
    };

    void OptionsChanged()
    {
        if (!_loaded || _syncing) return;
        if (_plan == null && !_progress.IsVisible) return;
        _work?.Cancel();
        Clear();
        _nothing.Text = "Compare again\nThe folders or options changed.";
        _summary.Text = "";
    }

    void Clear()
    {
        _plan = null;
        _all = [];
        _rows.Clear();
        _filterBar.IsVisible = false;
        _run.IsEnabled = false;
    }

    bool _syncing;

    /// <summary>The rows the chosen filter lists.</summary>
    void ShowRows()
    {
        if (_plan == null) return;
        var filter = _filter;
        _rows.ReplaceAll(_all.Where(r => filter switch
        {
            0 => r.IsChange,
            1 => r.Item.Action == SyncAction.Conflict,
            2 => r.Item.Action == SyncAction.Same,
            _ => true,
        }));
        _nothing.Text = _rows.Count > 0 ? "" : filter switch
        {
            0 when _plan.Conflicts == 0 => "Already in sync\nNothing to copy or delete with these options.",
            0 => "Nothing to copy or delete: only conflicts, which are left alone.",
            1 => "No conflicts", 2 => "Nothing is the same on both sides", _ => "Both folders are empty",
        };
    }

    async Task CompareAsync(string? after = null)
    {
        _work?.Cancel();
        var cts = _work = new CancellationTokenSource();
        Clear();
        _nothing.Text = "";
        _progress.IsVisible = _stop.IsVisible = true;
        _summary.Text = after ?? "Comparing…";
        var (lp, rp, o) = (_leftPath.Text ?? "", _rightPath.Text ?? "", Options());
        var counted = new ProgressFeed<int>(n => { if (after == null) _summary.Text = $"Compared {n:N0} items…"; });
        try
        {
            // A connection that dropped since is opened again first.
            var (left, right) = (await _left.LiveAsync(), await _right.LiveAsync());
            var plan = await Task.Run(() => SyncEngine.CompareAsync(left.Ops, lp, right.Ops, rp, o,
                counted.Report, cts.Token));
            counted.Stop();
            if (cts.IsCancellationRequested) return;
            _plan = plan;
            _all = plan.Items.Select(i => new SyncRow(i)).ToList();
            for (var i = 0; i < _filters.Length; i++)
            {
                var count = i switch { 0 => _all.Count(r => r.IsChange), 1 => plan.Conflicts, 2 => plan.Same, _ => _all.Count };
                _filters[i].Content = $"{FilterTitles[i]} ({count:N0})";
            }
            _filterBar.IsVisible = true;
            _filters[!plan.HasChanges && plan.Conflicts > 0 ? 1 : 0].IsChecked = true;
            ShowRows();
            UpdateSummary();
            if (after != null) _summary.Text = after;
        }
        catch (Exception) when (cts.IsCancellationRequested)
        {
            counted.Stop();
            if (_work == cts) { _nothing.Text = "Stopped\nCompare to start again."; _summary.Text = ""; }
        }
        catch (Exception e)
        {
            counted.Stop();
            _summary.Text = "";
            _nothing.Text = "Couldn't compare\n" + e.Message;
        }
        finally
        {
            counted.Stop();
            if (_work == cts) _progress.IsVisible = _stop.IsVisible = false;
        }
    }

    bool _summaryQueued;

    /// <summary>Checkboxes also change as rows scroll into view (cells are reused): one count for all of those together.</summary>
    void UpdateSummarySoon()
    {
        if (_summaryQueued) return;
        _summaryQueued = true;
        Dispatcher.UIThread.Post(() => { _summaryQueued = false; UpdateSummary(); }, DispatcherPriority.Background);
    }

    void UpdateSummary()
    {
        if (_plan == null) return;
        foreach (var r in _all) r.Item.Included = r.Included;
        var p = _plan;
        _summary.Text = !p.HasChanges && p.Conflicts == 0
            ? $"The folders already match ({p.Same} item{(p.Same == 1 ? "" : "s")} the same)."
            : $"{p.Adds} to add, {p.Updates} to update, {p.Deletes} to delete, {p.Conflicts} conflict{(p.Conflicts == 1 ? "" : "s")} (left alone) · {Format.Size(p.Bytes)} to copy";
        _run.IsEnabled = p.HasChanges;
        _run.Content = p.Deletes > 0 ? $"Sync and Delete {p.Deletes}" : "Sync";
    }

    async Task RunAsync()
    {
        if (_plan == null) return;
        UpdateSummary();
        if (_plan.Deletes > 0 && !await Dialogs.ConfirmAsync($"Delete {_plan.Deletes} item{(_plan.Deletes == 1 ? "" : "s")}?",
                "The sync deletes items that aren't in the source. Deleting on a server can't be undone.", "Sync and Delete", danger: true))
            return;
        var cts = _work = new CancellationTokenSource();
        _syncing = true;
        _run.IsEnabled = _compare.IsEnabled = false;
        _progress.IsVisible = _stop.IsVisible = true;
        var (lp, rp, plan) = (_leftPath.Text ?? "", _rightPath.Text ?? "", _plan);
        var step = new ProgressFeed<(int Done, int Total, string Current)>(s => _summary.Text = $"{s.Done} of {s.Total} · {s.Current}");
        SyncResult result;
        Location left, right;
        try
        {
            (left, right) = (await _left.LiveAsync(), await _right.LiveAsync());
            result = await Task.Run(() => SyncEngine.ExecuteAsync(plan, left.Ops, lp, right.Ops, rp, _app.ParallelTransfers,
                (done, total, current) => step.Report((done, total, current)), cts.Token));
        }
        catch (Exception e)
        {
            _run.IsEnabled = true;
            _summary.Text = e.Message;
            return;
        }
        finally
        {
            step.Stop();
            _syncing = false;
            _progress.IsVisible = _stop.IsVisible = false;
            _compare.IsEnabled = true;
        }
        var fav = (_right as Location.Remote)?.Session.FavoriteId ?? (_left as Location.Remote)?.Session.FavoriteId;
        _app.Log.Record(LogOperation.Sync, $"{lp} ⇄ {rp}", result.Failures.Count == 0 ? LogResult.Ok : LogResult.Failed,
            $"{result.Done} done, {result.Failures.Count} failed", fav);
        Synced?.Invoke(left, right);
        var said = (cts.IsCancellationRequested ? "Stopped: " : "Done: ") + $"{result.Done} change{(result.Done == 1 ? "" : "s")}" + (result.Failures.Count == 0 ? "." : $", {result.Failures.Count} failed.");
        _summary.Text = said;
        if (result.Failures.Count > 0)
            await Dialogs.InformAsync("Some items weren't synced", result.Failures[0].Message, string.Join("\n", result.Failures.Select(f => $"{f.Path}: {f.Message}")));
        if (IsVisible) await CompareAsync(said);
    }

    async Task SaveAsync()
    {
        var name = _synclet?.Name ?? await Dialogs.AskAsync("Save this sync", "It appears in the sidebar under Syncs.",
            $"{_left.Ops.LastComponent(_leftPath.Text ?? "")} ⇄ {_right.Ops.LastComponent(_rightPath.Text ?? "")}", "Save", n => string.IsNullOrWhiteSpace(n) ? "" : null);
        if (name == null) return;
        string? Fav(Location l) => l is Location.Remote r ? r.Session.FavoriteId : null;
        if ((_left.IsRemote && Fav(_left) == null) || (_right.IsRemote && Fav(_right) == null))
        {
            await Dialogs.InformAsync("Save the server first", "A saved sync can only use servers saved in the sidebar. Save this server, then save the sync.");
            return;
        }
        try
        {
            _app.Synclets.Save(new Synclet(_synclet?.Id ?? Synclet.NewId(), name, Fav(_left), _leftPath.Text ?? "", Fav(_right), _rightPath.Text ?? "", Options()));
            _app.NotifySavedItemsChanged();
            _summary.Text = $"Saved as “{name}”.";
        }
        catch (Exception e) { await Dialogs.InformAsync("Couldn't save the sync", e.Message); }
    }

    public sealed class SyncRow(SyncItem item)
    {
        public SyncItem Item { get; } = item;
        public bool Included { get; set; } = item.Included;
        public bool IsChange => Item.IsChange;
        public string Left => Describe(Item.Left);
        public string Right => Describe(Item.Right);
        static string Describe(Shellpane.Core.Sftp.FileAttributes? a) => a == null ? "–" : a.FileType == Shellpane.Core.Sftp.FileType.Directory ? "folder"
            : $"{Format.Size(a.Size ?? 0)}, {Format.ExplorerDate(a.ModificationDate)}";
        /// <summary>By date, rather than by how it's written.</summary>
        public static System.Collections.IComparer By(Func<SyncRow, Shellpane.Core.Sftp.FileAttributes?> side) =>
            Comparer<object>.Create((a, b) => (side((SyncRow)a)?.ModificationTime ?? 0).CompareTo(side((SyncRow)b)?.ModificationTime ?? 0));
        public string Path => Item.RelativePath + (Item.IsDirectory ? "/" : "");
        public string Why => Item.ConflictReason ?? Item.Reason;
        public string ActionText => Item.Action switch
        {
            SyncAction.CopyToRight => "Copy →",
            SyncAction.CopyToLeft => "← Copy",
            SyncAction.CreateFolderRight => "New folder →",
            SyncAction.CreateFolderLeft => "← New folder",
            SyncAction.DeleteRight => "Delete on the right",
            SyncAction.DeleteLeft => "Delete on the left",
            SyncAction.Conflict => "Conflict",
            _ => "Same",
        };
    }
}

public sealed class SettingsWindow : DialogWindow
{
    public SettingsWindow(AppServices app) : base("Options", null, width: 480)
    {
        var keys = new ComboBox
        {
            ItemsSource = new[] { "File Explorer (F5 refresh, F2 rename, Ctrl+Shift+N new folder)", "Commander (F5 copy, F6 move, F7 new folder, F8 delete, Space marks)" },
            SelectedIndex = app.CommanderKeys ? 1 : 0, HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var s = app.Settings;
        var up = new NumericUpDown { Minimum = 0, Maximum = 10_000_000, Increment = 100, Value = s.Get("bandwidth_up_kbps", 0), FormatString = "0" };
        var down = new NumericUpDown { Minimum = 0, Maximum = 10_000_000, Increment = 100, Value = s.Get("bandwidth_down_kbps", 0), FormatString = "0" };
        var parallel = new NumericUpDown { Minimum = 1, Maximum = 8, Value = s.Get("parallel_per_session", 3), FormatString = "0" };
        var hidden = new CheckBox { Content = "Show hidden files, folders and drives", IsChecked = app.ShowHidden };
        var terminals = Enum.GetValues<Services.Launcher.Terminal>();
        var terminal = new ComboBox { ItemsSource = terminals.Select(Services.Launcher.Title).ToList(), SelectedIndex = (int)Services.Launcher.Parse(s.Get<string?>("windows_terminal", null)), HorizontalAlignment = HorizontalAlignment.Stretch };
        var editor = new TextBox { Text = s.Get<string?>("default_editor", null) ?? "", Watermark = "Windows' default app for each file type" };
        AddContent(Dialogs.Field("Upload limit (KB/s, 0 = none)", up));
        AddContent(Dialogs.Field("Download limit (KB/s, 0 = none)", down));
        AddContent(Dialogs.Field("Files copied at once", parallel));
        AddContent(Dialogs.Field("Terminal", terminal, "Open in Terminal uses this. Windows Terminal falls back to PowerShell when it isn't installed."));
        AddContent(Dialogs.Field("Editor for F4 (path to an .exe)", editor, @"For example C:\Program Files\Microsoft VS Code\Code.exe"));
        AddContent(Dialogs.Field("Keyboard", keys, "Most shortcuts are the same either way: Enter, F2, Delete, Ctrl+C/X/V, Ctrl+F, Alt+Enter."));
        AddContent(hidden);
        AddContent(new TextBlock
        {
            Text = $"ssh: {Shellpane.Core.Ssh.SshCommand.Executable}\nSSH config: {Shellpane.Core.Ssh.SshConfig.DefaultPath}\nDatabase: {app.Database.Path}",
            FontSize = 11, TextWrapping = TextWrapping.Wrap,
        }.Res(TextBlock.ForegroundProperty, "SpTextMuted"));
        AddButton("Cancel", null, isCancel: true);
        AddCommandButton("Save", () =>
        {
            s.Set("bandwidth_up_kbps", (int)(up.Value ?? 0));
            s.Set("bandwidth_down_kbps", (int)(down.Value ?? 0));
            s.Set("parallel_per_session", (int)(parallel.Value ?? 3));
            s.Set("windows_terminal", terminals[Math.Max(0, terminal.SelectedIndex)].ToString());
            s.Set<string?>("default_editor", string.IsNullOrWhiteSpace(editor.Text) ? null : editor.Text.Trim().Trim('"'));
            app.ShowHidden = hidden.IsChecked == true;
            app.CommanderKeys = keys.SelectedIndex == 1;
            app.ApplyBandwidth();
            Close("saved");
        }, isDefault: true);
    }
}

/// <summary>What Shellpane did and how it went: connections, copies, renames, deletes, edits.</summary>
public sealed class ActivityWindow : Window
{
    public ActivityWindow(AppServices app)
    {
        Title = "Activity";
        Width = 860;
        Height = 520;
        Icon = DialogWindow.MainIcon;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var rows = new ObservableCollection<LogEntry>();
        void Load()
        {
            rows.Clear();
            try { foreach (var e in app.Log.Recent()) rows.Add(e); } catch { }
        }
        var grid = new DataGrid
        {
            AutoGenerateColumns = false, ItemsSource = rows, IsReadOnly = true, GridLinesVisibility = DataGridGridLinesVisibility.None,
            HeadersVisibility = DataGridHeadersVisibility.Column, CanUserSortColumns = true,
        };
        grid.Columns.Add(new DataGridTextColumn { Header = "When", Binding = new Binding(nameof(LogEntry.At)) { StringFormat = "{0:g}" }, Width = new DataGridLength(140) });
        grid.Columns.Add(new DataGridTextColumn { Header = "What", Binding = new Binding(nameof(LogEntry.Operation)), Width = new DataGridLength(100) });
        grid.Columns.Add(new DataGridTextColumn { Header = "Result", Binding = new Binding(nameof(LogEntry.Result)), Width = new DataGridLength(80) });
        grid.Columns.Add(new DataGridTextColumn { Header = "Item", Binding = new Binding(nameof(LogEntry.Path)), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        grid.Columns.Add(new DataGridTextColumn { Header = "Details", Binding = new Binding(nameof(LogEntry.Message)), Width = new DataGridLength(2, DataGridLengthUnitType.Star) });
        var clear = new Button { Content = "Clear" };
        clear.Click += (_, _) => { app.Log.Clear(); Load(); };
        var note = new TextBlock { Text = "Kept for 30 days. Never contains passwords.", VerticalAlignment = VerticalAlignment.Center, FontSize = 12 }.Res(TextBlock.ForegroundProperty, "SpTextMuted");
        var bar = new DockPanel { Margin = new Thickness(12, 8) };
        DockPanel.SetDock(clear, Dock.Right);
        bar.Children.Add(clear);
        bar.Children.Add(note);
        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Bottom);
        root.Children.Add(bar);
        root.Children.Add(grid);
        Content = root;
        Load();
        Action refresh = () => Dispatcher.UIThread.Post(Load);
        app.Log.Recorded += refresh;
        Closed += (_, _) => app.Log.Recorded -= refresh;
    }
}
