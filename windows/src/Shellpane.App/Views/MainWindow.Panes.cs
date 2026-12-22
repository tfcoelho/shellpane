using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Shellpane.App.Dialogs;
using Shellpane.App.Services;
using Shellpane.Core;

namespace Shellpane.App.Views;

/// <summary>Arranging panes: splitting, closing, dragging, layouts, picking one to send files to, and remembering them.</summary>
public sealed partial class MainWindow
{
    /// <summary>Lies over everything else: the picker while it's up, or the shape of a pane being dragged.</summary>
    readonly Panel _layer = new();
    TransferPicker? _picker;
    PaneMover? _mover;
    DispatcherTimer? _remember;

    /// <summary>The picker while it's up (for tests).</summary>
    internal TransferPicker? Picker => _picker;

    public void PaneActivated(PaneView pane)
    {
        if (pane == _active) return;
        _previous = _active;
        _active.SetActive(false);
        _active = pane;
        pane.SetActive(true);
        ActiveChanged();
    }

    public PaneView? OtherPane(PaneView from)
    {
        if (_previous != null && _previous != from && _area.Panes.ContainsKey(_previous.Id)) return _previous;
        var ordered = _area.Ordered.ToList();
        if (ordered.Count < 2) return null;
        var i = ordered.IndexOf(from);
        return ordered[(i + 1) % ordered.Count];
    }

    public PaneView? OnlyOtherPane(PaneView from)
    {
        var others = _area.Ordered.Where(p => p != from).ToList();
        return others.Count == 1 ? others[0] : null;
    }

    public void PaneChanged(PaneView pane)
    {
        if (_remember == null) return;  // still opening
        _remember.Stop();
        _remember.Start();
        if (pane == _active) ActiveChanged();
    }

    void StartRemembering()
    {
        _remember = new DispatcherTimer(TimeSpan.FromSeconds(1.5), DispatcherPriority.Background, (_, _) => Remember());
        _remember.Stop();
        Closing += (_, _) => Remember();
    }

    void Remember()
    {
        _remember?.Stop();
        PaneMemory.Save(App.Settings, _area, _active);
    }

    public void Reconnected(RemoteSession old, RemoteSession fresh)
    {
        foreach (var p in _area.Panes.Values) p.Rebind(old, fresh);
    }

    // Splitting and closing

    public void Split(PaneView pane, Edge edge) => SplitWith(pane, edge, new PaneView(this, Location.NewPane, ""));

    PaneView? SplitWith(PaneView pane, Edge edge, PaneView fresh)
    {
        if (_area.Layout.PaneIds.Count >= PaneLayout.MaxPanes)
        {
            pane.Say("Six panes is the most: close one to open another");
            return null;
        }
        if (!MakeRoom(_area.Layout.Inserting(fresh.Id, pane.Id, edge)))
        {
            pane.Say("There's no room for another pane here: close one, or make the window larger");
            return null;
        }
        _area.Add(fresh);
        _area.SetLayout(_area.Layout.Inserting(fresh.Id, pane.Id, edge));
        PaneActivated(fresh);
        fresh.FocusList();
        PaneChanged(fresh);
        return fresh;
    }

    /// <summary>Makes the window larger if these panes need it. False when the screen is too small for them.</summary>
    bool MakeRoom(PaneLayout layout)
    {
        var need = PaneArea.SmallestSize(layout);
        var have = _area.Bounds.Size;
        if (have.Width <= 0) return true;  // not shown yet
        var wider = Math.Max(0, need.Width - have.Width);
        var taller = Math.Max(0, need.Height - have.Height);
        if (wider == 0 && taller == 0) return true;
        if (WindowState != WindowState.Normal || Screens.ScreenFromWindow(this) is not { } screen) return false;
        var free = screen.WorkingArea.ToRect(screen.Scaling);
        if (Width + wider > free.Width || Height + taller > free.Height) return false;
        Width += wider;
        Height += taller;
        return true;
    }

    public void ClosePane(PaneView pane)
    {
        if (_area.Layout.Removing(pane.Id) is not PaneLayout rest)
        {
            // The window's last pane: it empties, and offers places to open.
            pane.BecomeEmpty();
            return;
        }
        _area.Remove(pane.Id);
        _area.SetLayout(rest);
        if (_previous == pane) _previous = null;
        if (_active == pane)
        {
            var next = _previous ?? _area.Ordered.First();
            _active = next;
            next.SetActive(true);
            _previous = null;
            next.FocusList();
        }
        PaneChanged(_active);
    }

    void CloseTabOrPane()
    {
        if (!_active.CloseTab()) ClosePane(_active);
    }

    internal void ApplyPresetForTest(LayoutPreset preset) => ApplyPreset(preset);

    /// <summary>
    /// Arranges the panes. With fewer places than panes, the folders of the ones that go become tabs of the last one, so
    /// nothing that was open is lost; with more, the new panes offer places to open.
    /// </summary>
    void ApplyPreset(LayoutPreset preset)
    {
        var existing = _area.Ordered.ToList();
        var count = PaneLayout.PaneCount(preset);
        var fresh = Enumerable.Range(0, Math.Max(0, count - existing.Count)).Select(_ => new PaneView(this, Location.NewPane, "")).ToList();
        var kept = existing.Take(count).Concat(fresh).ToList();
        var layout = PaneLayout.FromPreset(preset, kept.Select(p => p.Id).ToList());
        if (!MakeRoom(layout))
        {
            _active.Say($"There's no room for “{PaneLayout.Title(preset)}” on this screen");
            return;
        }
        foreach (var p in fresh) _area.Add(p);
        var last = kept[^1];
        foreach (var extra in existing.Skip(count))
        {
            _area.Remove(extra.Id);
            last.AddTabs(extra.Tabs.Where(t => t.Location is not Location.Start));
        }
        _area.SetLayout(layout);
        if (!kept.Contains(_active)) { _active.SetActive(false); _active = last; _active.SetActive(true); }
        if (_previous != null && !kept.Contains(_previous)) _previous = null;
        PaneChanged(_active);
    }

    // The keyboard between panes

    /// <summary>The nearest pane in a direction, by where the panes are on screen.</summary>
    void FocusNeighbour(Edge toward)
    {
        Rect Where(PaneView p) => p.TransformToVisual(_area) is { } m ? new Rect(p.Bounds.Size).TransformToAABB(m) : default;
        var here = Where(_active);
        double Away(Rect r) => toward switch
        {
            Edge.Left => here.X - r.Right, Edge.Right => r.X - here.Right, Edge.Top => here.Y - r.Bottom, _ => r.Y - here.Bottom,
        };
        // How far it is to the side of a straight line in that direction: 0 when the panes face each other.
        double Aside(Rect r) => toward.Axis() == Axis.Row
            ? Math.Max(0, Math.Max(r.Y - here.Center.Y, here.Center.Y - r.Bottom)) : Math.Max(0, Math.Max(r.X - here.Center.X, here.Center.X - r.Right));
        var next = _area.Ordered.Where(p => p != _active).Select(p => (Pane: p, At: Where(p))).Where(x => Away(x.At) > -1)
            .OrderBy(x => Aside(x.At)).ThenBy(x => Away(x.At)).Select(x => x.Pane).FirstOrDefault();
        if (next == null) return;
        PaneActivated(next);
        next.FocusList();
    }

    void FocusPaneNumber(int n)
    {
        var ordered = _area.Ordered.ToList();
        if (n < 0 || n >= ordered.Count) return;
        PaneActivated(ordered[n]);
        ordered[n].FocusList();
    }

    // Picking where to send files

    public async Task<PickedPlace?> PickPlaceAsync(PaneView from, PickRequest request)
    {
        if (_picker != null) return null;
        var panes = _area.Ordered.ToList();
        if (TransferPicker.Places(from, panes, request).Count == 0)
        {
            var alone = panes.Count == 1;
            var d = new DialogWindow(alone ? "There's no other pane or tab to use" : "None of the other panes or tabs can be used right now",
                alone ? "Open a second pane, choose where to go, then try again. Your selection stays." : "Open a folder in one of the other panes, then try again. Your selection stays.");
            d.AddButton(alone ? "Cancel" : "OK", null, isCancel: true, isDefault: !alone);
            if (alone) d.AddButton("Open a Pane", "open", isDefault: true);
            if (await d.ShowAsync<string>(this) == "open") Split(from, Edge.Right);
            return null;
        }
        var picker = _picker = new TransferPicker(from, panes, request);
        _layer.Children.Add(picker);
        void Leave(object? s, EventArgs e) => picker.Cancel();
        Deactivated += Leave;
        try { return await picker.Result; }
        finally
        {
            Deactivated -= Leave;
            _layer.Children.Remove(picker);
            _picker = null;
        }
    }

    // Dragging a pane or a tab

    public void BeginMove(PaneView pane, PaneTab? tab, PointerEventArgs e)
    {
        if (_mover != null) return;
        var mover = _mover = new PaneMover(_area, pane, tab, target =>
        {
            var moved = _mover;
            _mover = null;
            if (moved != null) _layer.Children.Remove(moved);
            if (target != null && moved != null) CrashGuard.Run(() => { Move(pane, moved.Tab, target); return Task.CompletedTask; }, "move pane");
        });
        _layer.Children.Add(mover);
        e.Pointer.Capture(mover);
    }

    internal void Move(PaneView pane, PaneTab? tab, MoveTarget target)
    {
        if (tab != null && pane.TabCount <= 1) tab = null;
        if (target is MoveTarget.Join join)
        {
            if (join.Pane == pane) return;
            if (tab != null) { if (pane.RemoveTab(tab) is { } one) join.Pane.Adopt([one]); }
            else
            {
                var tabs = pane.Tabs.ToList();
                var shown = pane.CurrentTab;
                ClosePane(pane);
                join.Pane.Adopt(tabs, shown);
            }
            PaneActivated(join.Pane);
            join.Pane.FocusList();
            PaneChanged(join.Pane);
            return;
        }
        if (tab == null)
        {
            _area.SetLayout(target switch
            {
                MoveTarget.Outer o => _area.Layout.MovingToOuter(pane.Id, o.Edge),
                MoveTarget.Beside b => _area.Layout.Moving(pane.Id, b.Pane.Id, b.Edge),
                _ => _area.Layout,
            });
            PaneActivated(pane);
            pane.FocusList();
            PaneChanged(pane);
            return;
        }
        if (_area.Layout.PaneIds.Count >= PaneLayout.MaxPanes || pane.RemoveTab(tab) is not { } taken) return;
        var fresh = new PaneView(this, [taken], 0, pane.View, pane.ZoomFactor);
        _area.Add(fresh);
        _area.SetLayout(target switch
        {
            MoveTarget.Outer o => _area.Layout.InsertingAtOuter(fresh.Id, o.Edge),
            MoveTarget.Beside b => _area.Layout.Inserting(fresh.Id, b.Pane.Id, b.Edge),
            _ => _area.Layout,
        });
        PaneActivated(fresh);
        fresh.FocusList();
        PaneChanged(fresh);
    }
}
