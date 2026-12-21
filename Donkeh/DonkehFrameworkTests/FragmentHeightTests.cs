using static Donkeh.UILab._;

namespace Donkeh.FrameworkTests;

/// <summary>
/// End-to-end regression tests for fragment height measurement through the
/// real component tree. A fragment-wrapped subtree inside a flex column
/// used to measure as zero height (intrinsic measurement skipped
/// <c>display:contents</c> children), collapsing its parent item and
/// overlapping the next sibling; authors had to work around fragments with
/// wrapper elements or manual heights.
/// </summary>
public sealed class FragmentHeightTests
{
    [Fact]
    public void FragmentContentMeasuresFullHeightInsideFlexColumnItem()
    {
        var page = RenderedHtml.Page(
            H("div", new Donkeh.UILab.Props { Id = "column" },
                H("div", new Donkeh.UILab.Props { Id = "item" },
                    F(
                        H("div", new Donkeh.UILab.Props { Id = "first" }),
                        H("div", new Donkeh.UILab.Props { Id = "second" }))),
                H("div", new Donkeh.UILab.Props { Id = "next" })));
        page.AddStylesheet(
            "#column { display: flex; flex-direction: column; }"
            + " #first { height: 50px; } #second { height: 30px; }"
            + " #next { height: 10px; }");

        var item = page.Find("#item");
        var next = page.Find("#next");

        Assert.Equal(80, item.Bounds.Height, 2);
        Assert.Equal(item.Bounds.Y + 80, next.Bounds.Y, 2);
    }

    [Fact]
    public void FragmentChildrenKeepTheirPlaceInBlockFlow()
    {
        var page = RenderedHtml.Page(
            H("div", new Donkeh.UILab.Props { Id = "before" }),
            F(H("div", new Donkeh.UILab.Props { Id = "inside" })),
            H("div", new Donkeh.UILab.Props { Id = "after" }));
        page.AddStylesheet(
            "#before { height: 40px; } #inside { height: 25px; } #after { height: 15px; }");

        var before = page.Find("#before");
        var inside = page.Find("#inside");
        var after = page.Find("#after");

        Assert.Equal(before.Bounds.Y + 40, inside.Bounds.Y, 2);
        Assert.Equal(inside.Bounds.Y + 25, after.Bounds.Y, 2);
    }
}
