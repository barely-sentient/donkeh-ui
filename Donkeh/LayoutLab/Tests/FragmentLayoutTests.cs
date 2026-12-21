using Donkeh.Data.Dom;

namespace Donkeh.LayoutLab.Tests;

/// <summary>
/// Regression tests for framework fragments (<c>display: contents</c>).
/// A fragment generates no box of its own, so every measurement and layout
/// path must see through it to its children. These cases pin the paths that
/// used to skip contents children entirely — flex/grid intrinsic sizing,
/// shrink-to-fit widths, inline runs and sibling margin collapsing — which
/// made fragment-wrapped content measure as height (or width) zero and
/// forced authors to work around fragments with wrapper elements.
/// </summary>
public class FragmentLayoutTests
{
    private static LayoutResult Lay(string css, IgniteSupportedDomNode root,
        float width = 1000, float height = 800)
    {
        var options = TestSupport.Options(width, height);
        options.TextMeasurer = TestSupport.FixedMeasurer.Instance;
        return TestSupport.Layout(TestSupport.Build(css), root, options);
    }

    private static IgniteSupportedDomNode Fragment(params IgniteSupportedDomNode[] children)
    {
        var fragment = new IgniteSupportedDomNode { IsFragment = true };
        fragment.Children = children;
        return fragment;
    }

    [Fact]
    public void FlexColumnItemContainingFragmentMeasuresItsChildrenHeight()
    {
        var root = TestSupport.Node("div", "root");
        var column = TestSupport.Node("div", "column");
        var item = TestSupport.Node("div", "item");
        var first = TestSupport.Node("div", "first");
        var second = TestSupport.Node("div", "second");
        var next = TestSupport.Node("div", "next");
        var fragment = Fragment(first, second);
        item.Children = [fragment];
        column.Children = [item, next];
        root.Children = [column];

        var result = Lay(
            "#column { display: flex; flex-direction: column; }"
            + " #first { height: 50px; } #second { height: 50px; }"
            + " #next { height: 10px; }",
            root);

        Assert.Equal(100, TestSupport.Box(result, item).BorderBox.Height, 3);
        Assert.Equal(100, TestSupport.Box(result, next).BorderBox.Y, 3);
        Assert.Equal(110, TestSupport.Box(result, column).BorderBox.Height, 3);
    }

    [Fact]
    public void NestedFragmentsMeasureThroughEveryLevel()
    {
        var root = TestSupport.Node("div", "root");
        var column = TestSupport.Node("div", "column");
        var item = TestSupport.Node("div", "item");
        var leaf = TestSupport.Node("div", "leaf");
        var inner = Fragment(leaf);
        var outer = Fragment(inner);
        item.Children = [outer];
        column.Children = [item];
        root.Children = [column];

        var result = Lay(
            "#column { display: flex; flex-direction: column; }"
            + " #leaf { height: 45px; }",
            root);

        Assert.Equal(45, TestSupport.Box(result, item).BorderBox.Height, 3);
        Assert.Equal(45, TestSupport.Box(result, column).BorderBox.Height, 3);
    }

    [Fact]
    public void ShrinkToFitContainerMeasuresWidthThroughFragment()
    {
        var root = TestSupport.Node("div", "root");
        var shrink = TestSupport.Node("div", "shrink");
        var wide = TestSupport.Node("div", "wide");
        var fragment = Fragment(wide);
        shrink.Children = [fragment];
        root.Children = [shrink];

        var result = Lay(
            "#shrink { display: inline-block; }"
            + " #wide { width: 200px; height: 10px; }",
            root);

        Assert.Equal(200, TestSupport.Box(result, shrink).BorderBox.Width, 3);
        Assert.Equal(10, TestSupport.Box(result, shrink).BorderBox.Height, 3);
    }

    [Fact]
    public void FragmentBetweenInlineSiblingsStaysOnTheSameLine()
    {
        var root = TestSupport.Node("div", "root");
        var before = TestSupport.Node("div", "before");
        var inside = TestSupport.Node("div", "inside");
        var after = TestSupport.Node("div", "after");
        var fragment = Fragment(inside);
        root.Children = [before, fragment, after];

        var result = Lay(
            "#root { width: 300px; }"
            + " #before, #inside, #after { display: inline-block; width: 50px; height: 20px; }",
            root);

        TestSupport.AssertRect(TestSupport.Box(result, before).BorderBox, 0, 0, 50, 20);
        TestSupport.AssertRect(TestSupport.Box(result, inside).BorderBox, 50, 0, 50, 20);
        TestSupport.AssertRect(TestSupport.Box(result, after).BorderBox, 100, 0, 50, 20);
        Assert.Equal(20, TestSupport.Box(result, root).BorderBox.Height, 3);
    }

    [Fact]
    public void FragmentChildMarginsCollapseWithOutsideSiblings()
    {
        var root = TestSupport.Node("div", "root");
        var first = TestSupport.Node("div", "first");
        var second = TestSupport.Node("div", "second");
        var third = TestSupport.Node("div", "third");
        var fragment = Fragment(second);
        root.Children = [first, fragment, third];

        var result = Lay(
            "#first { height: 10px; margin-bottom: 30px; }"
            + " #second { height: 10px; margin-top: 20px; }"
            + " #third { height: 10px; margin-top: 25px; }",
            root);

        // max(30, 20) collapses to 30, then max(0, 25) applies after second.
        Assert.Equal(40, TestSupport.Box(result, second).BorderBox.Y, 3);
        Assert.Equal(75, TestSupport.Box(result, third).BorderBox.Y, 3);
        Assert.Equal(85, TestSupport.Box(result, root).BorderBox.Height, 3);
    }

    [Fact]
    public void FragmentChildPercentageHeightResolvesAgainstRealParent()
    {
        var root = TestSupport.Node("div", "root");
        var child = TestSupport.Node("div", "child");
        var fragment = Fragment(child);
        root.Children = [fragment];

        var result = Lay(
            "#root { height: 200px; } #child { height: 50%; }",
            root);

        Assert.Equal(100, TestSupport.Box(result, child).BorderBox.Height, 3);
    }

    [Fact]
    public void FragmentInFlexRowPublishesUnionBoundsOfItsItems()
    {
        var root = TestSupport.Node("div", "root");
        var row = TestSupport.Node("div", "row");
        var first = TestSupport.Node("div", "first");
        var second = TestSupport.Node("div", "second");
        var fragment = Fragment(first, second);
        row.Children = [fragment];
        root.Children = [row];

        var result = Lay(
            "#row { display: flex; }"
            + " #first, #second { width: 100px; height: 30px; }",
            root);

        TestSupport.AssertRect(TestSupport.Box(result, first).BorderBox, 0, 0, 100, 30);
        TestSupport.AssertRect(TestSupport.Box(result, second).BorderBox, 100, 0, 100, 30);

        var fragmentBox = TestSupport.Box(result, fragment);
        Assert.Equal(200, fragmentBox.BorderBox.Width, 3);
        Assert.Equal(30, fragmentBox.BorderBox.Height, 3);
        Assert.Equal(30, fragment.Height, 3);
    }

    [Fact]
    public void GridAutoColumnSizesToFragmentContentWidth()
    {
        var root = TestSupport.Node("div", "root");
        var grid = TestSupport.Node("div", "grid");
        var item = TestSupport.Node("div", "item");
        var wide = TestSupport.Node("div", "wide");
        var tall = TestSupport.Node("div", "tall");
        var fragment = Fragment(wide, tall);
        item.Children = [fragment];
        grid.Children = [item];
        root.Children = [grid];

        // Inline-grid shrink-to-fits the container, so the auto column is
        // sized purely by the item's content contribution through the fragment.
        var result = Lay(
            "#grid { display: inline-grid; grid-template-columns: auto; }"
            + " #wide { width: 150px; height: 40px; }"
            + " #tall { height: 60px; }",
            root);

        Assert.Equal(150, TestSupport.Box(result, grid).BorderBox.Width, 3);
        Assert.Equal(150, TestSupport.Box(result, item).BorderBox.Width, 3);
        Assert.Equal(100, TestSupport.Box(result, grid).BorderBox.Height, 3);
    }

    [Fact]
    public void FloatInsideFragmentSharesTheSurroundingFormattingContext()
    {
        var root = TestSupport.Node("div", "root");
        var floated = TestSupport.Node("div", "floated");
        var bfc = TestSupport.Node("div", "bfc");
        var holder = TestSupport.Node("div", "holder");
        holder.Children = [floated];
        var fragment = Fragment(holder, bfc);
        root.Children = [fragment];

        var result = Lay(
            "#floated { float: left; width: 100px; height: 50px; }"
            + " #bfc { overflow: hidden; height: 10px; }",
            root);

        // A BFC root must not overlap the float, even though the float sits
        // inside a plain block inside a fragment.
        Assert.Equal(100, TestSupport.Box(result, bfc).BorderBox.X, 3);
    }

    [Fact]
    public void RelativeOffsetInsideFragmentResolvesAgainstRealParent()
    {
        var root = TestSupport.Node("div", "root");
        var relative = TestSupport.Node("div", "relative");
        var fragment = Fragment(relative);
        root.Children = [fragment];

        var result = Lay(
            "#root { width: 200px; }"
            + " #relative { position: relative; left: 50%; width: 10px; height: 10px; }",
            root);

        Assert.Equal(100, TestSupport.Box(result, relative).BorderBox.X, 3);
    }

    [Fact]
    public void BlockFragmentPublishesStackedHeight()
    {
        var root = TestSupport.Node("div", "root");
        var first = TestSupport.Node("div", "first");
        var second = TestSupport.Node("div", "second");
        var fragment = Fragment(first, second);
        root.Children = [fragment];

        var result = Lay(
            "#first { height: 50px; } #second { height: 20px; }",
            root);

        var fragmentBox = TestSupport.Box(result, fragment);
        Assert.Equal(70, fragmentBox.BorderBox.Height, 3);
        Assert.Equal(70, fragment.Height, 3);
        Assert.Equal(70, TestSupport.Box(result, root).BorderBox.Height, 3);
    }
}
