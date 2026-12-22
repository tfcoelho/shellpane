using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Shellpane.App.Theme;
using Shellpane.Core;

namespace Shellpane.App.Views;

/// <summary>Where a dragged pane or tab would go.</summary>
abstract record MoveTarget
{
    /// <summary>Along a whole side of the window.</summary>
    public sealed record Outer(Edge Edge) : MoveTarget;
    /// <summary>Beside a pane, taking half its space.</summary>
    public sealed record Beside(PaneView Pane, Edge Edge) : MoveTarget;
    /// <summary>Into a pane, as tabs.</summary>
    public sealed record Join(PaneView Pane) : MoveTarget;
}

/// <summary>
/// Dragging a pane or a tab: a green shape shows where it would land. Near the window's edge it goes along that whole side,
/// near a pane's edge beside that pane, and in a pane's middle it joins as tabs. Esc cancels.
/// </summary>
sealed class PaneMover : Canvas
{
    readonly PaneArea _area;
    readonly PaneView _pane;
    readonly PaneTab? _tab;
    readonly Action<MoveTarget?> _drop;
    readonly Border _preview = new() { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(2), IsVisible = false, IsHitTestVisible = false };
    readonly Border _ghost;
    MoveTarget? _target;
    bool _over;

    public PaneMover(PaneArea area, PaneView pane, PaneTab? tab, Action<MoveTarget?> drop)
    {
        _area = area;
        _pane = pane;
        // A pane's only tab is the pane itself.
        _tab = pane.TabCount > 1 ? tab : null;
        _drop = drop;
        Background = Brushes.Transparent;
        Cursor = new Cursor(StandardCursorType.SizeAll);
        _preview.Res(Border.BorderBrushProperty, "SpAccentText");
        _preview.Background = new SolidColorBrush(Color.Parse("#2bb39c"), 0.25);
        var title = _tab?.Title ?? (pane.TabCount > 1 ? $"{pane.CurrentTab.Title} and {pane.TabCount - 1} more" : pane.CurrentTab.Title);
        _ghost = new Border
        {
            Child = new TextBlock { Text = title, FontSize = 12, Foreground = Brushes.White }, Background = new SolidColorBrush(Color.Parse("#e61c1c20")),
            CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 5), IsHitTestVisible = false,
        };
        Children.Add(_preview);
        Children.Add(_ghost);
        if (_tab == null) pane.Opacity = 0.6;
    }

    public PaneTab? Tab => _tab;

    /// <summary>Where a point in the pane area leads, for a pane or tab picked up from <paramref name="from"/>.</summary>
    public static MoveTarget? TargetAt(Point p, PaneArea area, PaneView from, bool isTab)
    {
        const double outer = 28, inner = 0.28;
        var size = area.Bounds.Size;
        if (!new Rect(size).Contains(p)) return null;
        var panes = area.Ordered.ToList();
        var adds = isTab;  // a tab leaving its pane makes one more pane
        var roomForMore = !adds || panes.Count < PaneLayout.MaxPanes;
        if (panes.Count > 1 && roomForMore)
        {
            var distances = new (Edge Edge, double D)[] { (Edge.Left, p.X), (Edge.Right, size.Width - p.X), (Edge.Top, p.Y), (Edge.Bottom, size.Height - p.Y) };
            var (edge, d) = distances.MinBy(x => x.D);
            if (d < outer) return new MoveTarget.Outer(edge);
        }
        foreach (var pane in panes)
        {
            if (pane.TransformToVisual(area) is not { } m) continue;
            var r = new Rect(pane.Bounds.Size).TransformToAABB(m);
            if (!r.Contains(p)) continue;
            if (pane == from && !isTab) return null;  // on itself
            var shares = new (Edge Edge, double D)[]
            {
                (Edge.Left, (p.X - r.X) / r.Width), (Edge.Right, (r.Right - p.X) / r.Width), (Edge.Top, (p.Y - r.Y) / r.Height), (Edge.Bottom, (r.Bottom - p.Y) / r.Height),
            };
            var (edge, share) = shares.MinBy(x => x.D);
            var fits = edge.Axis() == Axis.Row ? r.Width >= 2 * PaneArea.MinPaneWidth : r.Height >= 2 * PaneArea.MinPaneHeight;
            if (share < inner && roomForMore && fits) return new MoveTarget.Beside(pane, edge);
            return pane == from ? null : new MoveTarget.Join(pane);
        }
        return null;
    }

    Rect PreviewOf(MoveTarget t)
    {
        static Rect Side(Rect r, Edge e, double share) => e switch
        {
            Edge.Left => r.WithWidth(r.Width * share),
            Edge.Right => new Rect(r.X + r.Width * (1 - share), r.Y, r.Width * share, r.Height),
            Edge.Top => r.WithHeight(r.Height * share),
            _ => new Rect(r.X, r.Y + r.Height * (1 - share), r.Width, r.Height * share),
        };
        Rect In(Visual v) => v.TransformToVisual(this) is { } m ? new Rect(v.Bounds.Size).TransformToAABB(m) : default;
        return (t switch
        {
            MoveTarget.Outer o => Side(In(_area), o.Edge, 1.0 / 3),
            MoveTarget.Beside b => Side(In(b.Pane), b.Edge, 0.5),
            MoveTarget.Join j => In(j.Pane),
            _ => default,
        }).Deflate(3);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var p = e.GetPosition(this);
        SetLeft(_ghost, p.X + 14);
        SetTop(_ghost, p.Y + 10);
        _target = TargetAt(e.GetPosition(_area), _area, _pane, _tab != null);
        _preview.IsVisible = _target != null;
        if (_target == null) return;
        var r = PreviewOf(_target);
        SetLeft(_preview, r.X);
        SetTop(_preview, r.Y);
        _preview.Width = Math.Max(0, r.Width);
        _preview.Height = Math.Max(0, r.Height);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        e.Handled = true;
        End(_target);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        End(null);
    }

    public void End(MoveTarget? target)
    {
        if (_over) return;
        _over = true;
        _pane.Opacity = 1;
        _drop(target);
    }
}
