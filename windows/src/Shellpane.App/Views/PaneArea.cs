using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Shellpane.Core;

namespace Shellpane.App.Views;

/// <summary>
/// Lays out the panes as the PaneLayout says: rows and columns of panes with draggable dividers between them.
/// Dragging a divider keeps the new sizes in the layout, so a later split or close starts from them.
/// </summary>
public sealed class PaneArea : Decorator
{
    readonly Dictionary<Guid, PaneView> _panes = new();

    /// <summary>No pane gets smaller than this.</summary>
    public const double MinPaneWidth = 220, MinPaneHeight = 140;

    /// <summary>The smallest room these panes fit in, dividers included.</summary>
    public static Size SmallestSize(PaneLayout layout)
    {
        if (layout is not PaneLayout.Split s) return new Size(MinPaneWidth, MinPaneHeight);
        var parts = s.Children.Select(SmallestSize).ToList();
        var dividers = 4 * (parts.Count - 1);
        return s.Axis == Axis.Row ? new Size(parts.Sum(p => p.Width) + dividers, parts.Max(p => p.Height))
                                  : new Size(parts.Max(p => p.Width), parts.Sum(p => p.Height) + dividers);
    }

    public PaneArea(PaneLayout layout) => Layout = layout;

    public PaneLayout Layout { get; private set; }

    public IReadOnlyDictionary<Guid, PaneView> Panes => _panes;

    /// <summary>Panes in reading order: left to right, top to bottom.</summary>
    public IEnumerable<PaneView> Ordered => Layout.PaneIds.Where(_panes.ContainsKey).Select(id => _panes[id]);

    public void Add(PaneView pane) => _panes[pane.Id] = pane;

    public void Remove(Guid id) => _panes.Remove(id);

    public void SetLayout(PaneLayout layout)
    {
        Layout = layout;
        Rebuild();
    }

    public void Rebuild()
    {
        // Panes are reused: detach them from their old parents first. A lone pane sits directly in this decorator,
        // so let go of the old tree as a whole before taking panes out of its grids.
        Child = null;
        foreach (var p in _panes.Values)
        {
            if (p.Parent is Panel panel) panel.Children.Remove(p);
            else if (p.Parent is Decorator d) d.Child = null;
        }
        Child = Build(Layout, []);
    }

    Control Build(PaneLayout layout, List<int> path)
    {
        if (layout is PaneLayout.Pane leaf) return _panes.TryGetValue(leaf.Id, out var pane) ? pane : new Border();
        var split = (PaneLayout.Split)layout;
        var grid = new Grid();
        var row = split.Axis == Axis.Row;
        for (var i = 0; i < split.Children.Count; i++)
        {
            if (i > 0)
            {
                if (row) grid.ColumnDefinitions.Add(new ColumnDefinition(4, GridUnitType.Pixel));
                else grid.RowDefinitions.Add(new RowDefinition(4, GridUnitType.Pixel));
                var splitter = new GridSplitter
                {
                    ResizeDirection = row ? GridResizeDirection.Columns : GridResizeDirection.Rows,
                    Background = Avalonia.Media.Brushes.Transparent,
                };
                splitter.Cursor = new Cursor(row ? StandardCursorType.SizeWestEast : StandardCursorType.SizeNorthSouth);
                if (row) Grid.SetColumn(splitter, i * 2 - 1); else Grid.SetRow(splitter, i * 2 - 1);
                var myPath = path.ToList();
                splitter.DragCompleted += (_, _) => KeepSizes(grid, row, myPath);
                grid.Children.Add(splitter);
            }
            var size = new GridLength(split.Sizes[i] * 1000, GridUnitType.Star);
            if (row) grid.ColumnDefinitions.Add(new ColumnDefinition(size) { MinWidth = MinPaneWidth });
            else grid.RowDefinitions.Add(new RowDefinition(size) { MinHeight = MinPaneHeight });
            var child = Build(split.Children[i], [.. path, i]);
            if (row) Grid.SetColumn(child, i * 2); else Grid.SetRow(child, i * 2);
            grid.Children.Add(child);
        }
        return grid;
    }

    void KeepSizes(Grid grid, bool row, List<int> path)
    {
        var actual = row
            ? grid.ColumnDefinitions.Where((_, i) => i % 2 == 0).Select(c => c.ActualWidth).ToList()
            : grid.RowDefinitions.Where((_, i) => i % 2 == 0).Select(r => r.ActualHeight).ToList();
        var total = actual.Sum();
        if (total <= 0) return;
        Layout = Layout.WithSizes(path, actual.Select(a => a / total).ToList());
    }
}
