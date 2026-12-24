using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.Vision;

namespace PreviewClone.Core.Tests.M3;

public sealed class OcrGeometryTests
{
    [Fact]
    public void PagePixelsToPoints_MapsTheRenderOntoUserSpace()
    {
        var page = PdfPageGeometry.Letter; // 612 x 792 pt
        var m = OcrGeometry.PagePixelsToPoints(page, 1224, 1584); // 2 px per pt

        TestSupport.Near(new PointD(0, 792), m.Transform(new PointD(0, 0)));
        TestSupport.Near(new PointD(612, 0), m.Transform(new PointD(1224, 1584)));
        TestSupport.Near(new PointD(50, 742), m.Transform(new PointD(100, 100)));
    }

    [Fact]
    public void PagePixelsToPoints_HonoursRotation()
    {
        var page = PdfPageGeometry.Letter with { Rotation = PageRotation.Rotate90 };
        var m = OcrGeometry.PagePixelsToPoints(page, 792, 612); // displayed landscape, 1 px per pt

        // The displayed top-left corner of a page rotated 90° clockwise is the page's bottom-left in user space.
        TestSupport.Near(new PointD(0, 0), m.Transform(new PointD(0, 0)));
        TestSupport.Near(page.PageToDisplay.Transform(new PointD(100, 200)), OcrGeometry.PagePointsToPixels(page, 792, 612).Transform(new PointD(100, 200)));
    }

    [Fact]
    public void ToPdfTextLayer_SortsThenMapsQuads()
    {
        var result = new OcrResult([Line("World", 0, 300, 10), Line("Hello", 0, 100, 10)], "en", VisionTier.CpuFallback);

        var layer = OcrGeometry.ToPdfTextLayer(result, 2, PdfPageGeometry.Letter, 612, 792);

        Assert.Equal(CoordinateSpaceKind.PdfPagePoints, layer.Space);
        Assert.Equal("Hello\nWorld", layer.Text);
        TestSupport.Near(new RectD(0, 792 - 110, 50, 10), layer.Lines[0].Quad.Bounds);
        Assert.Equal(TextLayerSource.Ocr, layer.Source);
    }

    [Fact]
    public void ToImageTextLayer_ScalesFromTheOcrInputToTheFrame()
    {
        var result = new OcrResult([Line("Hi", 10, 20, 5)], null, VisionTier.NpuNative);

        var layer = OcrGeometry.ToImageTextLayer(result, 0, 100, 50, 400, 200);

        TestSupport.Near(new RectD(40, 80, 200, 20), layer.Lines[0].Words[0].Quad.Bounds);
        Assert.Equal(CoordinateSpaceKind.ImagePixels, layer.Space);
    }

    [Fact]
    public void SortReadingOrder_ReadsColumnsBeforeRows()
    {
        // A title spanning both columns, then two columns with aligned rows, then a full-width footer.
        OcrLine[] lines =
        [
            Line("R2", 300, 200, 10), Line("L1", 0, 100, 10), Line("a wide title over both columns here now", 0, 20, 10),
            Line("R1", 300, 100, 10), Line("L2", 0, 200, 10), Line("footer text across the whole page width ok", 0, 300, 10),
        ];

        var sorted = OcrGeometry.SortReadingOrder(lines);

        Assert.Equal(["a wide title over both columns here now", "L1", "L2", "R1", "R2", "footer text across the whole page width ok"], sorted.Select(l => l.Text));
    }

    [Fact]
    public void SortReadingOrder_DeskewsRotatedScans()
    {
        var rotate = Matrix2D.CreateRotation(4, new PointD(0, 0));
        OcrLine[] lines =
        [
            Rotated(Line("second line of the scanned text", 0, 140, 30), rotate),
            Rotated(Line("first line of the scanned text", 0, 100, 30), rotate),
            Rotated(Line("third line of the scanned text", 0, 180, 30), rotate),
        ];

        Assert.Equal(["first", "second", "third"], OcrGeometry.SortReadingOrder(lines).Select(l => l.Words[0].Text));
    }

    [Fact]
    public void HitTestAndSelection_CoverWordsAcrossLines()
    {
        var layer = Layer(Line("alpha beta gamma", 0, 0, 10), Line("delta epsilon", 0, 20, 10));

        Assert.Equal(new TextPosition(0, 1), OcrGeometry.HitTest(layer, new PointD(75, 5)));
        Assert.Null(OcrGeometry.HitTest(layer, new PointD(500, 500)));
        Assert.Equal(new TextPosition(1, 1), OcrGeometry.Nearest(layer, new PointD(110, 29)));

        var range = OcrGeometry.Select(layer, new PointD(30, 25), new PointD(75, 5))!.Value; // dragged backwards
        Assert.Equal("beta gamma\ndelta", OcrGeometry.GetText(layer, range));
        var quads = OcrGeometry.GetSelectionQuads(layer, range);
        Assert.Equal(2, quads.Count);
        TestSupport.Near(new RectD(50, 0, 100, 10), quads[0].Bounds);
        Assert.True(OcrGeometry.IsOverText(layer, new PointD(10, 25)));
    }

    [Fact]
    public void SelectAll_CopiesTheWholeLayerAndEmptyLayersSelectNothing()
    {
        var layer = Layer(Line("one two", 0, 0, 10), Line("three", 0, 20, 10));

        Assert.Equal("one two\nthree", OcrGeometry.GetText(layer, OcrGeometry.SelectAll(layer)!.Value));
        Assert.Null(OcrGeometry.SelectAll(TextLayer.Empty(0, CoordinateSpaceKind.ImagePixels)));
        Assert.Null(OcrGeometry.Select(TextLayer.Empty(0, CoordinateSpaceKind.ImagePixels), default, default));
    }

    [Fact]
    public void ToScreen_UsesTheCoordinateMapper()
    {
        var mapper = new ImageCoordinateMapper(100, 100, new RectD(0, 0, 200, 200), new ViewportTransform());

        var screen = OcrGeometry.ToScreen([QuadD.FromRect(new RectD(10, 10, 10, 10))], mapper);

        TestSupport.Near(mapper.ToScreen(new RectD(10, 10, 10, 10)), screen[0].Bounds);
    }

    [Fact]
    public void RemoveWordsIn_DropsWordsUnderRedactionBoxes_SoCopyNeverIncludesThem()
    {
        var layer = Layer(Line("Account 12345678 closed", 0, 0, 20), Line("Secret", 0, 40, 20));
        var range = OcrGeometry.SelectAll(layer);

        var filtered = OcrGeometry.RemoveWordsIn(layer, [new RectD(55, 2, 40, 16), new RectD(0, 38, 60, 24)]);

        Assert.Equal("Account closed", OcrGeometry.GetText(filtered, OcrGeometry.SelectAll(filtered)!.Value));
        Assert.DoesNotContain("12345678", filtered.Text, StringComparison.Ordinal);
        Assert.Single(filtered.Lines);
        Assert.Equal("Account 12345678 closed\nSecret", OcrGeometry.GetText(layer, range!.Value));
        Assert.Same(layer, OcrGeometry.RemoveWordsIn(layer, [new RectD(500, 500, 10, 10)]));
    }

    // Words are 50 px wide each (word i spans x + 50i .. x + 50i + 50), lines `height` tall at top `y`.
    internal static OcrLine Line(string text, double x, double y, double height)
    {
        var words = text.Split(' ').Select((w, i) => new OcrWord(w, QuadD.FromRect(new RectD(x + (i * 50), y, 50, height)), 0.9)).ToArray();
        return OcrLine.FromWords(words);
    }

    private static OcrLine Rotated(OcrLine line, Matrix2D m) => OcrGeometry.TransformLines([line], m)[0];

    private static TextLayer Layer(params OcrLine[] lines) => new(0, CoordinateSpaceKind.ImagePixels, lines, TextLayerSource.Ocr, "en", VisionTier.CpuFallback);
}
