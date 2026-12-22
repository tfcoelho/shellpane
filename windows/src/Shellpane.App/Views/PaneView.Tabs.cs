using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Shellpane.App.Services;
using Shellpane.App.Theme;

namespace Shellpane.App.Views;

/// <summary>A pane's tabs: opening, closing, switching, and handing them to other panes.</summary>
public sealed partial class PaneView
{
    public IReadOnlyList<PaneTab> Tabs => _tabs;
    public PaneTab CurrentTab => Tab;
    public int TabCount => _tabs.Count;
    public int CurrentTabIndex => _current;

    /// <summary>A new tab beside this one, showing the same folder unless told otherwise.</summary>
    public void NewTab(Location? location = null, string? path = null)
    {
        LeaveTab();
        _tabs.Insert(_current + 1, new PaneTab(location ?? Location, path ?? CurrentPath));
        _current++;
        EnterTab();
    }

    public bool CloseTab() => CloseTab(_current);

    /// <summary>Closes a tab. The one you're looking at stays, unless it's the one that closes. False for the only tab.</summary>
    public bool CloseTab(int index)
    {
        if (_tabs.Count <= 1 || index < 0 || index >= _tabs.Count) return false;
        if (index == _current)
        {
            EndSearch();
            _tabs.RemoveAt(index);
            _current = Math.Min(_current, _tabs.Count - 1);
            EnterTab();
            return true;
        }
        _tabs.RemoveAt(index);
        if (index < _current) _current--;
        RenderTabs();
        _host.PaneChanged(this);
        return true;
    }

    void CloseTabOrPane(int index)
    {
        if (!CloseTab(index)) _host.ClosePane(this);
    }

    void CloseOtherTabs(int keep)
    {
        var tab = _tabs[keep];
        if (tab != Tab) LeaveTab();
        _tabs.RemoveAll(t => t != tab);
        _current = 0;
        EnterTab();
    }

    public void SwitchTab(int delta)
    {
        if (_tabs.Count > 1) GoToTab((_current + delta + _tabs.Count) % _tabs.Count);
    }

    void GoToTab(int index)
    {
        if (index == _current || index < 0 || index >= _tabs.Count) return;
        LeaveTab();
        _current = index;
        EnterTab();
    }

    void LeaveTab()
    {
        Tab.SelectedName = CurrentRow is { Depth: 0 } row ? row.Name : null;
        EndSearch();
    }

    void EnterTab()
    {
        _filterBox.Text = Tab.Filter;
        _filterBox.IsVisible = Tab.Filter.Length > 0;
        _grid.SelectedItems.Clear();
        _ = ReloadAsync();
    }

    /// <summary>Takes a tab out, to live in another pane. Not the last one: then the whole pane moves.</summary>
    public PaneTab? RemoveTab(PaneTab tab)
    {
        var i = _tabs.IndexOf(tab);
        return i >= 0 && CloseTab(i) ? tab : null;
    }

    /// <summary>Tabs from another pane join this one, with where they've been, and the first of them is shown.</summary>
    public void Adopt(IReadOnlyList<PaneTab> tabs, PaneTab? show = null)
    {
        if (tabs.Count == 0) return;
        LeaveTab();
        if (_tabs.Count == 1 && Tab.Location is Location.Start) _tabs.Clear();  // an empty pane simply becomes them
        _tabs.AddRange(tabs);
        _current = Math.Max(0, _tabs.IndexOf(show ?? tabs[0]));
        EnterTab();
    }

    /// <summary>Everything in it closes, and it offers places to open instead.</summary>
    public void BecomeEmpty()
    {
        if (_tabs.Count == 1 && IsStartPage) return;
        EndSearch();
        _tabs.Clear();
        _tabs.Add(new PaneTab(Location.NewPane, ""));
        _current = 0;
        EnterTab();
    }

    /// <summary>Tabs added at the end without leaving the one that's shown (a layout with fewer panes keeps their folders this way).</summary>
    public void AddTabs(IEnumerable<PaneTab> tabs)
    {
        _tabs.AddRange(tabs);
        RenderTabs();
        _host.PaneChanged(this);
    }

    void RenderTabs()
    {
        _tabStrip.Children.Clear();
        for (var i = 0; i < _tabs.Count; i++)
        {
            var index = i;
            var t = _tabs[i];
            var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            label.Children.Add(TabIcon(t));
            label.Children.Add(new TextBlock { Text = t.Title, MaxWidth = 200, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
            if (_tabs.Count > 1)
            {
                var x = Icons.Button(Icons.Close, "Close tab (Ctrl+W, or middle-click the tab)", () => CloseTab(index), 9);
                x.Padding = new Thickness(2);
                label.Children.Add(x);
            }
            var b = new Button
            {
                Content = label, Padding = new Thickness(10, 3, 6, 3), Focusable = false, CornerRadius = new CornerRadius(4, 4, 0, 0),
                BorderThickness = new Thickness(0), Tag = t,
            };
            if (i == _current) b.Res(Button.BackgroundProperty, "SpBg"); else b.Background = Brushes.Transparent;
            b.Click += (_, _) => GoToTab(index);
            b.AddHandler(PointerReleasedEvent, (_, e) =>
            {
                // Middle click closes the tab, as in browsers and Explorer.
                if (e.InitialPressMouseButton != MouseButton.Middle || !new Rect(b.Bounds.Size).Contains(e.GetPosition(b))) return;
                e.Handled = true;
                CloseTabOrPane(index);
            }, RoutingStrategies.Tunnel);
            b.ContextRequested += (_, e) =>
            {
                KeyTrace.Log($"tab menu: tab {index + 1} ({t.Title})");
                _host.PaneActivated(this);
                var menu = TabMenu(index);
                menu.Placement = PlacementMode.BottomEdgeAlignedLeft;
                menu.Open(b);
                e.Handled = true;
            };
            ToolTip.SetTip(b, WhereIs(t));
            _tabStrip.Children.Add(b);
        }
    }

    static Control TabIcon(PaneTab t)
    {
        if (t.Location is Location.Remote r) return Icons.Dot(r.Session.Colour, 7);
        if (t.Location is Location.Start) return Icons.Make(Icons.Plus, 12, "SpTextMuted");
        // The folder's own icon, as on an Explorer tab.
        var shell = t.Path.Length == 0 ? ShellIcons.ForStock(ShellIcons.Stock.ThisPC) : ShellIcons.ForLocal(t.Path, true);
        return Icons.Image(shell, Icons.Folder, 16, "SpAccentText");
    }

    /// <summary>A tab's place in full: "deploy@web1:/var/www", or a path on this PC.</summary>
    public static string WhereIs(PaneTab t) => t.Location switch
    {
        Location.Remote r => $"{r.Session.Target.DisplayName}:{t.Path}",
        Location.Start => "New Pane",
        _ => t.Path.Length == 0 ? "This PC" : t.Path,
    };

    /// <summary>Where a tab is drawn in <paramref name="relativeTo"/>; null when it's scrolled out of the tab strip.</summary>
    public Rect? TabBounds(PaneTab tab, Visual relativeTo)
    {
        var b = _tabStrip.Children.FirstOrDefault(c => c.Tag == tab);
        if (b == null || b.TransformToVisual(relativeTo) is not { } m || b.FindAncestorOfType<ScrollViewer>() is not { } strip) return null;
        if (strip.TransformToVisual(relativeTo) is not { } sm) return null;
        var visible = new Rect(b.Bounds.Size).TransformToAABB(m).Intersect(new Rect(strip.Bounds.Size).TransformToAABB(sm));
        return visible.Width >= 24 && visible.Height > 8 ? visible : null;
    }

    // Dragging a tab, or the pane by the empty part of its tab row, to somewhere else in the window

    (Point At, PaneTab? Tab)? _moveStart;

    void WatchForMoves(Control row)
    {
        row.AddHandler(PointerPressedEvent, (_, e) =>
        {
            _moveStart = null;
            if (!e.GetCurrentPoint(row).Properties.IsLeftButtonPressed || e.Source is not Visual v) return;
            var button = v.FindAncestorOfType<Button>(includeSelf: true);
            while (button != null && button.Tag is not PaneTab && button.FindAncestorOfType<Button>() is { } outer)
            {
                if (outer.Tag is PaneTab) return;  // a tab's × only closes
                button = outer;
            }
            if (button != null && button.Tag is not PaneTab) return;  // +, split and close
            _moveStart = (e.GetPosition(row), button?.Tag as PaneTab);
        }, RoutingStrategies.Tunnel);
        row.AddHandler(PointerMovedEvent, (_, e) =>
        {
            if (_moveStart is not var (at, tab)) return;
            if (!e.GetCurrentPoint(row).Properties.IsLeftButtonPressed) { _moveStart = null; return; }
            var p = e.GetPosition(row);
            if (Math.Abs(p.X - at.X) < 8 && Math.Abs(p.Y - at.Y) < 8) return;
            _moveStart = null;
            _host.BeginMove(this, tab, e);
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        row.AddHandler(PointerReleasedEvent, (_, _) => _moveStart = null, RoutingStrategies.Tunnel, handledEventsToo: true);
    }
}
