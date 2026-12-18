namespace Shellpane.Core;

public enum Axis { Row, Column }

public enum Edge { Left, Right, Top, Bottom }

public static class EdgeExtensions
{
    public static Axis Axis(this Edge e) => e is Edge.Left or Edge.Right ? Core.Axis.Row : Core.Axis.Column;
    /// <summary>Whether something placed at this edge comes first in its row or column.</summary>
    public static bool IsLeading(this Edge e) => e is Edge.Left or Edge.Top;
}

public enum LayoutPreset { SideBySide, Stacked, TwoOverOne, OneOverTwo, ThreeColumns, FourInARow, Grid, ThreeOverTwo, ThreeOverThree }

/// <summary>
/// How the window's panes are arranged: a pane, or a row or column of smaller layouts with their sizes.
/// Every change splits or closes a pane, as in VS Code, so any arrangement comes from the same few moves.
/// </summary>
public abstract class PaneLayout : IEquatable<PaneLayout>
{
    /// <summary>The most panes a window holds.</summary>
    public const int MaxPanes = 6;

    public sealed class Pane(Guid id) : PaneLayout
    {
        public Guid Id { get; } = id;
    }

    /// <summary>Sizes are each child's share of the split, adding up to 1.</summary>
    public sealed class Split(Axis axis, IReadOnlyList<PaneLayout> children, IReadOnlyList<double> sizes) : PaneLayout
    {
        public Axis Axis { get; } = axis;
        public IReadOnlyList<PaneLayout> Children { get; } = children;
        public IReadOnlyList<double> Sizes { get; } = sizes;
    }

    public static PaneLayout Even(Axis axis, params PaneLayout[] children) =>
        new Split(axis, children, Enumerable.Repeat(1.0 / children.Length, children.Length).ToList());

    public static int PaneCount(LayoutPreset p) => p switch
    {
        LayoutPreset.SideBySide or LayoutPreset.Stacked => 2,
        LayoutPreset.TwoOverOne or LayoutPreset.OneOverTwo or LayoutPreset.ThreeColumns => 3,
        LayoutPreset.FourInARow or LayoutPreset.Grid => 4,
        LayoutPreset.ThreeOverTwo => 5,
        _ => 6,
    };

    public static string Title(LayoutPreset p) => p switch
    {
        LayoutPreset.SideBySide => "Two Side by Side",
        LayoutPreset.Stacked => "Two Stacked",
        LayoutPreset.TwoOverOne => "Two on Top, One Below",
        LayoutPreset.OneOverTwo => "One on Top, Two Below",
        LayoutPreset.ThreeColumns => "Three Columns",
        LayoutPreset.FourInARow => "Four in a Row",
        LayoutPreset.Grid => "Grid of Four",
        LayoutPreset.ThreeOverTwo => "Three on Top, Two Below",
        _ => "Grid of Six",
    };

    /// <summary>This arrangement with these panes. Needs PaneCount(preset) ids.</summary>
    public static PaneLayout FromPreset(LayoutPreset preset, IReadOnlyList<Guid> ids)
    {
        if (ids.Count < PaneCount(preset)) throw new ArgumentException("Not enough panes for this layout.");
        PaneLayout P(int i) => new Pane(ids[i]);
        PaneLayout Row(params int[] i) => Even(Core.Axis.Row, i.Select(P).ToArray());
        return preset switch
        {
            LayoutPreset.SideBySide => Row(0, 1),
            LayoutPreset.Stacked => Even(Core.Axis.Column, P(0), P(1)),
            LayoutPreset.TwoOverOne => Even(Core.Axis.Column, Row(0, 1), P(2)),
            LayoutPreset.OneOverTwo => Even(Core.Axis.Column, P(0), Row(1, 2)),
            LayoutPreset.ThreeColumns => Row(0, 1, 2),
            LayoutPreset.FourInARow => Row(0, 1, 2, 3),
            LayoutPreset.Grid => Even(Core.Axis.Column, Row(0, 1), Row(2, 3)),
            LayoutPreset.ThreeOverTwo => Even(Core.Axis.Column, Row(0, 1, 2), Row(3, 4)),
            _ => Even(Core.Axis.Column, Row(0, 1, 2), Row(3, 4, 5)),
        };
    }

    /// <summary>The panes in reading order: left to right, top to bottom.</summary>
    public IReadOnlyList<Guid> PaneIds => this switch
    {
        Pane p => [p.Id],
        Split s => s.Children.SelectMany(c => c.PaneIds).ToList(),
        _ => [],
    };

    public bool Contains(Guid id) => PaneIds.Contains(id);

    /// <summary>A new pane beside <paramref name="target"/>, taking half of the target's space, as a split does.</summary>
    public PaneLayout Inserting(Guid newId, Guid target, Edge edge)
    {
        switch (this)
        {
            case Pane p when p.Id == target:
                return edge.IsLeading() ? Even(edge.Axis(), new Pane(newId), this) : Even(edge.Axis(), this, new Pane(newId));
            case Pane:
                return this;
            case Split s:
                var i = s.Children.ToList().FindIndex(c => c is Pane cp && cp.Id == target);
                if (s.Axis == edge.Axis() && i >= 0)
                {
                    var c = s.Children.ToList();
                    var sz = s.Sizes.ToList();
                    sz[i] /= 2;
                    var at = edge.IsLeading() ? i : i + 1;
                    c.Insert(at, new Pane(newId));
                    sz.Insert(at, sz[i]);
                    return new Split(s.Axis, c, sz);
                }
                return new Split(s.Axis, s.Children.Select(ch => ch.Inserting(newId, target, edge)).ToList(), s.Sizes);
        }
        return this;
    }

    /// <summary>A new pane along a whole side of the layout, taking its fair share.</summary>
    public PaneLayout InsertingAtOuter(Guid newId, Edge edge)
    {
        if (this is Split s && s.Axis == edge.Axis())
        {
            var share = 1.0 / (s.Children.Count + 1);
            var sz = s.Sizes.Select(x => x * (1 - share)).ToList();
            var c = s.Children.ToList();
            sz.Insert(edge.IsLeading() ? 0 : sz.Count, share);
            c.Insert(edge.IsLeading() ? 0 : c.Count, new Pane(newId));
            return new Split(s.Axis, c, sz);
        }
        return edge.IsLeading() ? Even(edge.Axis(), new Pane(newId), this) : Even(edge.Axis(), this, new Pane(newId));
    }

    /// <summary>Without this pane; its neighbours take over its space. null when it was the last one.</summary>
    public PaneLayout? Removing(Guid id)
    {
        switch (this)
        {
            case Pane p:
                return p.Id == id ? null : this;
            case Split s:
                var kept = new List<PaneLayout>();
                var keptSizes = new List<double>();
                for (var i = 0; i < s.Children.Count; i++)
                {
                    var left = s.Children[i].Removing(id);
                    if (left == null) continue;
                    // A child that collapsed into the same direction as this split joins it.
                    if (left is Split inner && inner.Axis == s.Axis)
                    {
                        kept.AddRange(inner.Children);
                        keptSizes.AddRange(inner.Sizes.Select(x => x * s.Sizes[i]));
                    }
                    else
                    {
                        kept.Add(left);
                        keptSizes.Add(s.Sizes[i]);
                    }
                }
                if (kept.Count == 0) return null;
                if (kept.Count == 1) return kept[0];
                var total = keptSizes.Sum();
                return new Split(s.Axis, kept, keptSizes.Select(x => x / total).ToList());
        }
        return this;
    }

    /// <summary>Moves a pane beside another one. Unchanged if it's the same pane or either isn't here.</summary>
    public PaneLayout Moving(Guid id, Guid target, Edge edge)
    {
        if (id == target || !Contains(id) || !Contains(target) || Removing(id) is not PaneLayout rest) return this;
        return rest.Inserting(id, target, edge);
    }

    /// <summary>Moves a pane to a whole side of the layout. Unchanged if it's the only pane.</summary>
    public PaneLayout MovingToOuter(Guid id, Edge edge)
    {
        if (!Contains(id) || Removing(id) is not PaneLayout rest) return this;
        return rest.InsertingAtOuter(id, edge);
    }

    /// <summary>The same arrangement with new sizes for one split, found by its path of child indexes from the top.</summary>
    public PaneLayout WithSizes(IReadOnlyList<int> path, IReadOnlyList<double> sizes)
    {
        if (this is not Split s) return this;
        if (path.Count == 0) return new Split(s.Axis, s.Children, sizes);
        var c = s.Children.ToList();
        c[path[0]] = c[path[0]].WithSizes(path.Skip(1).ToList(), sizes);
        return new Split(s.Axis, c, s.Sizes);
    }

    public bool Equals(PaneLayout? other) => (this, other) switch
    {
        (Pane a, Pane b) => a.Id == b.Id,
        (Split a, Split b) => a.Axis == b.Axis && a.Children.SequenceEqual(b.Children) &&
                              a.Sizes.Zip(b.Sizes).All(z => Math.Abs(z.First - z.Second) < 1e-9) && a.Sizes.Count == b.Sizes.Count,
        _ => false,
    };

    public override bool Equals(object? obj) => obj is PaneLayout l && Equals(l);
    public override int GetHashCode() => PaneIds.Aggregate(17, (h, id) => h * 31 + id.GetHashCode());

    public override string ToString() => this switch
    {
        Pane p => p.Id.ToString()[..4],
        Split s => $"{s.Axis}({string.Join(", ", s.Children.Zip(s.Sizes).Select(z => $"{z.First}:{z.Second:0.##}"))})",
        _ => "?",
    };
}
