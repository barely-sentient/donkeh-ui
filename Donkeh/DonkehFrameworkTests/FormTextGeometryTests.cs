using System.Diagnostics;
using System.Reflection;
using Donkeh.LayoutLab;
using Donkeh.Testing;
using Donkeh.UILab;
using Donkeh.Windowing;
using static Donkeh.UILab._;

namespace Donkeh.FrameworkTests;

/// <summary>
/// Regression coverage for form-control line boxes, caret mapping and text
/// highlighting geometry. The caret and highlight must be derived from the same
/// painted line layout, including auto height, min-height, flex stretch, wrapped
/// lines, empty lines and whitespace collapsing.
/// </summary>
public sealed class FormTextGeometryTests
{
    [Fact]
    public void FixedHeightInputCentersItsLineBox()
    {
        var page = Render(
            """
            input.text-input {
              height: 30px;
              box-sizing: border-box;
              padding: 0 12px;
              font-size: 14px;
              line-height: 1.45;
              border: 1px solid #d2d2d7;
            }
            """,
            H("input", new Props { Id = "field", ClassName = "text-input", Value = "hello" }));

        var box = page.Find("#field").Box!;
        Assert.Equal(30, box.BorderBox.Height, 3);
        Assert.Equal(28, box.ContentBox.Height, 3);
        Assert.Equal(14 * 1.45f, box.Text!.Size.Height, 3);
        Assert.Equal(
            box.ContentBox.Y + (box.ContentBox.Height - box.Text.Size.Height) * 0.5f,
            box.TextOrigin.Y,
            3);
    }

    [Fact]
    public void AutoHeightInputWithMinHeightCentersAfterFinalHeight()
    {
        var page = Render(
            """
            input {
              height: auto;
              min-height: 60px;
              box-sizing: border-box;
              padding: 8px;
              font-size: 16px;
              line-height: 1.5;
              border: 1px solid #d2d2d7;
            }
            """,
            H("input", new Props { Id = "field", Value = "hello" }));

        var box = page.Find("#field").Box!;
        Assert.Equal(60, box.BorderBox.Height, 3);
        Assert.Equal(42, box.ContentBox.Height, 3);
        Assert.Equal(24, box.Text!.Size.Height, 3);
        Assert.Equal(box.ContentBox.Y + 9, box.TextOrigin.Y, 3);
    }

    [Fact]
    public void EmptyAutoHeightInputKeepsAFullLineBox()
    {
        var page = Render(
            """
            input {
              display: block;
              width: 200px;
              height: auto;
              padding: 6px;
              font-size: 16px;
              line-height: 1.5;
              border: 1px solid #d2d2d7;
              box-sizing: border-box;
            }
            """,
            H("input", new Props { Id = "field", Value = string.Empty }));

        var box = page.Find("#field").Box!;
        Assert.Equal(38, box.BorderBox.Height, 3);
        Assert.Equal(24, box.ContentBox.Height, 3);
        Assert.Single(box.Text!.Lines);
        Assert.Equal(box.ContentBox.Y, box.TextOrigin.Y, 3);
    }

    [Fact]
    public void EmptyAutoHeightTextareaKeepsAFullLineBox()
    {
        var page = Render(
            """
            textarea {
              display: block;
              width: 200px;
              height: auto;
              padding: 8px;
              font-size: 12px;
              line-height: 1.5;
              border: 1px solid #d2d2d7;
              box-sizing: border-box;
              white-space: pre-wrap;
            }
            """,
            H("textarea", new Props { Id = "field", Value = string.Empty }));

        var box = page.Find("#field").Box!;
        Assert.Equal(36, box.BorderBox.Height, 3);
        Assert.Equal(18, box.ContentBox.Height, 3);
        Assert.Single(box.Text!.Lines);
        Assert.Equal(box.ContentBox.Y, box.TextOrigin.Y, 3);
    }

    [Fact]
    public void AutoHeightTextareaStaysTopAlignedWhenMinHeightExpandsIt()
    {
        var page = Render(
            """
            textarea {
              display: block;
              width: 200px;
              height: auto;
              min-height: 72px;
              padding: 8px;
              font-size: 12px;
              line-height: 1.45;
              border: 1px solid #d2d2d7;
              box-sizing: border-box;
              white-space: pre-wrap;
            }
            """,
            H("textarea", new Props { Id = "field", Value = "a\nb" }));

        var box = page.Find("#field").Box!;
        Assert.Equal(72, box.BorderBox.Height, 3);
        Assert.Equal(2, box.Text!.Lines.Length);
        Assert.Equal(box.ContentBox.Y, box.TextOrigin.Y, 3);
    }

    [Fact]
    public void FlexStretchRecomputesInputTextCentering()
    {
        var page = Render(
            """
            .row { display: flex; height: 100px; align-items: stretch; }
            input {
              height: auto;
              box-sizing: border-box;
              padding: 0 8px;
              font-size: 14px;
              line-height: 1.5;
              border: 1px solid #d2d2d7;
            }
            """,
            H("div", new Props { ClassName = "row" },
                H("input", new Props { Id = "field", Value = "hello" })));

        var box = page.Find("#field").Box!;
        Assert.Equal(100, box.BorderBox.Height, 3);
        Assert.Equal(98, box.ContentBox.Height, 3);
        Assert.Equal(21, box.Text!.Size.Height, 3);
        Assert.Equal(
            box.ContentBox.Y + (box.ContentBox.Height - box.Text.Size.Height) * 0.5f,
            box.TextOrigin.Y,
            3);
    }

    [Fact]
    public void EmptyLinesMapToTheirOwnVisualLinesAndColumns()
    {
        var text = "a\n\nb";
        var layout = TextLayoutEngine.Layout(
            text,
            new TextStyle(
                "sans-serif", 14, 400, false, 0xFF000000, 0, 20,
                TextAlign.Start, TextDecoration.None, WhiteSpace.PreWrap, Direction.LeftToRight),
            new FixedMeasurer(),
            500,
            WhiteSpace.PreWrap,
            OverflowWrap.Normal,
            0,
            TextOverflow.Clip);

        Assert.Equal(3, layout.Lines.Length);
        Assert.Equal(0, DonkehWindow.FindControlLine(layout.Lines, 0));
        Assert.Equal(0, DonkehWindow.FindControlLine(layout.Lines, 1));
        Assert.Equal(1, DonkehWindow.FindControlLine(layout.Lines, 2));
        Assert.Equal(2, DonkehWindow.FindControlLine(layout.Lines, 3));
        Assert.Equal(2, DonkehWindow.MapColumnToSource(layout.Lines[1], 0));
        Assert.Equal(0, DonkehWindow.MapSourceToColumn(layout.Lines[1], 2));
        Assert.Equal(3, DonkehWindow.MapColumnToSource(layout.Lines[2], 0));
    }

    [Fact]
    public void WrappedBoundaryMapsToTheStartOfTheNextLine()
    {
        var text = "hello world again";
        var layout = TextLayoutEngine.Layout(
            text,
            new TextStyle(
                "sans-serif", 10, 400, false, 0xFF000000, 0, 20,
                TextAlign.Start, TextDecoration.None, WhiteSpace.PreWrap, Direction.LeftToRight),
            new FixedMeasurer(),
            60,
            WhiteSpace.PreWrap,
            OverflowWrap.Normal,
            0,
            TextOverflow.Clip);

        Assert.Equal(3, layout.Lines.Length);
        Assert.Equal(0, DonkehWindow.FindControlLine(layout.Lines, 5));
        Assert.Equal(1, DonkehWindow.FindControlLine(layout.Lines, 6));
        Assert.Equal(5, DonkehWindow.MapSourceToColumn(layout.Lines[0], 5));
        Assert.Equal(0, DonkehWindow.MapSourceToColumn(layout.Lines[1], 6));
        Assert.Equal(5, DonkehWindow.MapColumnToSource(layout.Lines[0], 5));
        Assert.Equal(6, DonkehWindow.MapColumnToSource(layout.Lines[1], 0));
    }

    [Fact]
    public void TextTransformKeepsBufferOffsetsAlignedWithShapedText()
    {
        var page = Render(
            """
            input {
              height: 30px;
              box-sizing: border-box;
              padding: 0 8px;
              font-size: 14px;
              line-height: 1.5;
              text-transform: uppercase;
            }
            """,
            H("input", new Props { Id = "field", Value = "hello" }));

        var box = page.Find("#field").Box!;
        Assert.Equal("HELLO", box.Text!.Text);
        Assert.Equal(
            3,
            DonkehWindow.MapControlOffsetToLayout(3, "hello", box.Text.Text, placeholder: false));
        Assert.Equal(
            3,
            DonkehWindow.MapLayoutOffsetToControl(3, rawLength: 5, layoutLength: 5));
    }

    [Fact]
    public void CaretRectUsesPaintedInputOriginAndLineHeight()
    {
        var window = new DonkehWindow(new WindowSettings());
        var page = RenderWithMeasurer(
            window,
            """
            input {
              display: block;
              width: 240px;
              height: 30px;
              box-sizing: border-box;
              padding: 0 12px;
              font-family: Arial, sans-serif;
              font-size: 14px;
              line-height: 1.45;
              border: 1px solid #d2d2d7;
            }
            """,
            H("input", new Props { Id = "field", Value = "hello" }));

        var field = page.Find("#field");
        var box = field.Box!;
        var line = Assert.Single(box.Text!.Lines);
        var caret = InvokeCaretRect(window, page, field, "hello", 5);
        var style = box.Text.Style;
        var expectedX = box.TextOrigin.X + line.X
            + window.Fonts.Measure("hello", in style).Width;

        Assert.Equal(expectedX, caret.X, 2);
        Assert.Equal(box.TextOrigin.Y + line.Y, caret.Y, 2);
        Assert.Equal(line.Height, caret.Height, 2);
    }

    [Fact]
    public void CaretAtWrappedBoundaryUsesTheNextVisualLine()
    {
        var window = new DonkehWindow(new WindowSettings());
        var page = RenderWithMeasurer(
            window,
            """
            textarea {
              display: block;
              width: 60px;
              height: auto;
              padding: 0;
              border: 0;
              font-family: Arial, sans-serif;
              font-size: 14px;
              line-height: 20px;
              white-space: pre-wrap;
            }
            """,
            H("textarea", new Props { Id = "field", Value = "hello world again" }));

        var field = page.Find("#field");
        var box = field.Box!;
        Assert.True(box.Text!.Lines.Length >= 2);
        var second = box.Text.Lines[1];
        var caret = InvokeCaretRect(window, page, field, "hello world again", second.SourceStart);

        Assert.Equal(box.TextOrigin.Y + second.Y, caret.Y, 2);
        Assert.Equal(box.TextOrigin.X + second.X, caret.X, 2);
    }

    [Fact]
    public void SelectionHighlightFollowsEmptyAndWrappedLines()
    {
        var window = new DonkehWindow(new WindowSettings());
        var page = RenderWithMeasurer(
            window,
            """
            textarea {
              display: block;
              width: 300px;
              height: 120px;
              padding: 8px;
              border: 1px solid #d2d2d7;
              box-sizing: border-box;
              font-family: Arial, sans-serif;
              font-size: 14px;
              line-height: 20px;
              white-space: pre-wrap;
            }
            """,
            H("textarea", new Props { Id = "field", Value = "a\n\nb" }));

        var field = page.Find("#field");
        var box = field.Box!;
        var layout = box.Text!;
        Assert.Equal(3, layout.Lines.Length);
        var lastLine = layout.Lines[2];
        var rects = InvokeSelectionRects(
            window,
            box,
            layout,
            lastLine.SourceStart,
            lastLine.SourceStart + lastLine.SourceLength);

        var rect = Assert.Single(rects);
        Assert.Equal(box.TextOrigin.Y + lastLine.Y, rect.Y, 2);
        Assert.Equal(lastLine.Height, rect.Height, 2);
        Assert.Equal(box.TextOrigin.X, rect.X, 2);
    }

    private static Rect InvokeCaretRect(
        DonkehWindow window,
        ComponentTestHarness page,
        TestElement field,
        string value,
        int caretIndex)
    {
        var type = typeof(DonkehWindow);
        SetField(type, window, "_focused", field.Element);
        SetField(type, window, "_editText", value);
        SetField(type, window, "_caretIndex", caretIndex);
        SetField(type, window, "_layoutResult", page.Layout);
        SetField(type, window, "_caretCacheValid", false);
        SetField(type, window, "_caretBlinkStart", Stopwatch.GetTimestamp());
        SetField(type, window, "_selection", null);

        var method = type.GetMethod(
            "TryGetCaretRect",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var args = new object?[] { null };
        Assert.True((bool)method.Invoke(window, args)!);
        return (Rect)args[0]!;
    }

    private static List<Rect> InvokeSelectionRects(
        DonkehWindow window,
        LayoutBox box,
        TextLayout layout,
        int start,
        int end)
    {
        var buffer = new InstructionBuffer();
        var method = typeof(DonkehWindow).GetMethod(
            "PaintControlSelectionRects",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        method.Invoke(window, [buffer, box, layout, start, end, true]);
        var rects = new List<Rect>();

        foreach (var instruction in buffer.Span)
        {
            rects.Add(instruction.Rect);
        }

        return rects;
    }

    private static void SetField(Type type, object target, string name, object? value)
    {
        type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
    }

    private static ComponentTestHarness RenderWithMeasurer(
        DonkehWindow window,
        string css,
        params Node[] body) =>
        ComponentTest.Render(
            H("html", null, H("body", null, body)),
            options =>
            {
                options.TextMeasurer = new TrueTypeTextMeasurer(window.Fonts);
                options.Stylesheets.Add(css);
            });

    private static ComponentTestHarness Render(string css, params Node[] body) =>
        ComponentTest.Render(
            H("html", null, H("body", null, body)),
            options => options.Stylesheets.Add(css));

    private sealed class FixedMeasurer : ITextMeasurer
    {
        public TextMetrics Measure(ReadOnlySpan<char> text, in TextStyle style) =>
            new(text.Length * 10, style.FontSize * 0.8f, style.FontSize * 0.2f);

        public TextMetrics Measure(string text, in TextStyle style) =>
            Measure(text.AsSpan(), in style);
    }
}
