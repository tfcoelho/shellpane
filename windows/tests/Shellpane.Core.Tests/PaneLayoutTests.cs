using Shellpane.Core;
using Xunit;
using static Shellpane.Core.PaneLayout;

namespace Shellpane.Core.Tests;

public class PaneLayoutTests
{
    readonly Guid a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid(), d = Guid.NewGuid();

    static bool Close(IReadOnlyList<double> x, params double[] y) => x.Count == y.Length && x.Zip(y).All(z => Math.Abs(z.First - z.Second) < 1e-4);

    [Fact]
    public void SplittingAPaneTakesHalfItsSpace()
    {
        var two = new Pane(a).Inserting(b, a, Edge.Right);
        Assert.Equal(new Split(Axis.Row, [new Pane(a), new Pane(b)], [0.5, 0.5]), two);
        var three = (Split)two.Inserting(c, b, Edge.Right);
        Assert.Equal([a, b, c], three.PaneIds);
        Assert.True(Close(three.Sizes, 0.5, 0.25, 0.25));
    }

    [Fact]
    public void SplittingTheOtherWayNests()
    {
        var l = FromPreset(LayoutPreset.SideBySide, [a, b]).Inserting(c, b, Edge.Bottom);
        Assert.Equal(new Split(Axis.Row, [new Pane(a), new Split(Axis.Column, [new Pane(b), new Pane(c)], [0.5, 0.5])], [0.5, 0.5]), l);
    }

    [Fact]
    public void LeadingEdgesComeFirst()
    {
        Assert.Equal([b, a], new Pane(a).Inserting(b, a, Edge.Left).PaneIds);
        Assert.Equal([b, a], new Pane(a).Inserting(b, a, Edge.Top).PaneIds);
    }

    [Fact]
    public void AnOuterEdgeSpansTheWholeLayout()
    {
        var l = (Split)FromPreset(LayoutPreset.SideBySide, [a, b]).InsertingAtOuter(c, Edge.Bottom);
        Assert.Equal(Axis.Column, l.Axis);
        Assert.Equal(new Pane(c), l.Children[1]);
        var four = (Split)FromPreset(LayoutPreset.ThreeColumns, [a, b, c]).InsertingAtOuter(d, Edge.Right);
        Assert.True(Close(four.Sizes, 0.25, 0.25, 0.25, 0.25));
    }

    [Fact]
    public void RemovingGivesTheSpaceBack()
    {
        var three = FromPreset(LayoutPreset.SideBySide, [a, b]).Inserting(c, b, Edge.Right);
        var two = (Split)three.Removing(c)!;
        Assert.True(Close(two.Sizes, 2.0 / 3, 1.0 / 3));
        Assert.Null(new Pane(a).Removing(a));
        Assert.Equal(new Pane(b), FromPreset(LayoutPreset.SideBySide, [a, b]).Removing(a));
    }

    [Fact]
    public void ACollapsedSplitJoinsItsParent()
    {
        PaneLayout l = new Split(Axis.Row, [new Pane(a), new Split(Axis.Column, [new Pane(b), new Split(Axis.Row, [new Pane(c), new Pane(d)], [0.5, 0.5])], [0.5, 0.5])], [0.5, 0.5]);
        var r = (Split)l.Removing(b)!;
        Assert.Equal(Axis.Row, r.Axis);
        Assert.Equal([a, c, d], r.PaneIds);
        Assert.True(Close(r.Sizes, 0.5, 0.25, 0.25));
    }

    [Fact]
    public void MovingRearranges()
    {
        var l = (Split)FromPreset(LayoutPreset.ThreeColumns, [a, b, c]).MovingToOuter(a, Edge.Bottom);
        Assert.Equal([b, c, a], l.PaneIds);
        Assert.Equal(Axis.Column, l.Axis);
        Assert.Equal(FromPreset(LayoutPreset.SideBySide, [a, b]), FromPreset(LayoutPreset.SideBySide, [a, b]).Moving(a, a, Edge.Left));
        Assert.Equal([b, a], FromPreset(LayoutPreset.SideBySide, [a, b]).Moving(a, b, Edge.Right).PaneIds);
    }

    [Fact]
    public void PresetsHaveTheirPaneCounts()
    {
        var ids = Enumerable.Range(0, 6).Select(_ => Guid.NewGuid()).ToList();
        foreach (var p in Enum.GetValues<LayoutPreset>())
            Assert.Equal(PaneCount(p), FromPreset(p, ids).PaneIds.Count);
    }
}
