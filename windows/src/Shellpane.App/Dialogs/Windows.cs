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
    SyncPlan? _plan;
    CancellationTokenSource? _work;
    readonly Synclet? _synclet;

    public SyncWindow(AppServices app, Location left, string leftPath, Location right, string rightPath, Synclet? synclet)
    {
        _app = app;
        _left = left;
        _right = right;
        _synclet = synclet;
        Title = synclet?.Name ?? "Sync Folders";
        Width = 900;
        Height = 680;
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
                box.Bind(ToggleButton.IsCheckedProperty, new Binding(nameof(SyncRow.Included)) { Mode = BindingMode.TwoWay });
                box.IsCheckedChanged += (_, _) => UpdateSummarySoon();
                return box;
            }),
        });
        grid.Columns.Add(new DataGridTextColumn { Header = "Action", Binding = new Binding(nameof(SyncRow.ActionText)), IsReadOnly = true, Width = new DataGridLength(170) });
        grid.Columns.Add(new DataGridTextColumn { Header = "Item", Binding = new Binding(nameof(SyncRow.Path)), IsReadOnly = true, Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        grid.Columns.Add(new DataGridTextColumn { Header = "Why", Binding = new Binding(nameof(SyncRow.Why)), IsReadOnly = true, Width = new DataGridLength(220) });

        _compare.Click += async (_, _) => await CompareAsync();
        _run.Click += async (_, _) => await RunAsync();
        var save = new Button { Content = synclet == null ? "Save as Sync…" : "Save Changes" };
        save.Click += async (_, _) => await SaveAsync();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(save);
        buttons.Children.Add(_compare);
        buttons.Children.Add(_run);

        var top = new StackPanel { Spacing = 10 };
        top.Children.Add(sides);
        top.Children.Add(options);
        top.Children.Add(checks);
        top.Children.Add(Dialogs.Field("Leave out (patterns, comma-separated)", _excludes));
        top.Children.Add(_progress);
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
        root.Children.Add(new Border { Child = grid, BorderThickness = new Thickness(1) }.Res(Border.BorderBrushProperty, "SpBorder"));
        Content = root;
        _summary.Text = "Choose the options, then Compare to see what would change. Nothing changes until you press Sync.";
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

    async Task CompareAsync()
    {
        _work?.Cancel();
        var cts = _work = new CancellationTokenSource();
        _rows.Clear();
        _run.IsEnabled = false;
        _progress.IsVisible = true;
        _summary.Text = "Comparing…";
        var (lp, rp, o) = (_leftPath.Text ?? "", _rightPath.Text ?? "", Options());
        var counted = new ProgressFeed<int>(n => _summary.Text = $"Compared {n} items…");
        try
        {
            var plan = await Task.Run(() => SyncEngine.CompareAsync(_left.Ops, lp, _right.Ops, rp, o,
                counted.Report, cts.Token));
            counted.Stop();
            if (cts.IsCancellationRequested) return;
            _plan = plan;
            _rows.ReplaceAll(plan.Items.Where(i => i.Action != SyncAction.Same).Select(i => new SyncRow(i)));
            UpdateSummary();
        }
        catch (Exception e) when (!cts.IsCancellationRequested)
        {
            counted.Stop();
            _summary.Text = e.Message;
        }
        finally
        {
            counted.Stop();
            _progress.IsVisible = false;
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
        foreach (var r in _rows) r.Item.Included = r.Included;
        var p = _plan;
        _summary.Text = !p.HasChanges && p.Conflicts == 0
            ? $"The folders already match ({p.Same} item{(p.Same == 1 ? "" : "s")} the same)."
            : $"{p.Adds} to add, {p.Updates} to update, {p.Deletes} to delete, {p.Conflicts} conflict{(p.Conflicts == 1 ? "" : "s")} (unticked) · {Format.Size(p.Bytes)} to copy";
        _run.IsEnabled = p.HasChanges;
    }

    async Task RunAsync()
    {
        if (_plan == null) return;
        UpdateSummary();
        if (_plan.Deletes > 0 && !await Dialogs.ConfirmAsync($"Delete {_plan.Deletes} item{(_plan.Deletes == 1 ? "" : "s")}?",
                "The sync deletes items that aren't in the source. Deleting on a server can't be undone.", "Sync and Delete", danger: true))
            return;
        var cts = _work = new CancellationTokenSource();
        _run.IsEnabled = _compare.IsEnabled = false;
        _progress.IsVisible = true;
        var (lp, rp, plan) = (_leftPath.Text ?? "", _rightPath.Text ?? "", _plan);
        var step = new ProgressFeed<(int Done, int Total, string Current)>(s => _summary.Text = $"{s.Done} of {s.Total} · {s.Current}");
        var result = await Task.Run(() => SyncEngine.ExecuteAsync(plan, _left.Ops, lp, _right.Ops, rp, _app.ParallelTransfers,
            (done, total, current) => step.Report((done, total, current)), cts.Token));
        step.Stop();
        _progress.IsVisible = false;
        _compare.IsEnabled = true;
        var fav = (_right as Location.Remote)?.Session.FavoriteId ?? (_left as Location.Remote)?.Session.FavoriteId;
        _app.Log.Record(LogOperation.Sync, $"{lp} ⇄ {rp}", result.Failures.Count == 0 ? LogResult.Ok : LogResult.Failed,
            $"{result.Done} done, {result.Failures.Count} failed", fav);
        _summary.Text = result.Failures.Count == 0 ? $"Done: {result.Done} change{(result.Done == 1 ? "" : "s")}." : $"{result.Failures.Count} items failed.";
        if (result.Failures.Count > 0)
            await Dialogs.InformAsync("Some items weren't synced", result.Failures[0].Message, string.Join("\n", result.Failures.Select(f => $"{f.Path}: {f.Message}")));
        await CompareAsync();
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
