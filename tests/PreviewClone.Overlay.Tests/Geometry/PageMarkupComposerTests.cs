using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Overlay.Geometry;
using PreviewClone.Overlay.Model;

namespace PreviewClone.Overlay.Tests.Geometry;

/// <summary>Markup on page thumbnails (<see cref="PageMarkupComposer"/>, <see cref="PageMarkupSnapshot"/>).</summary>
public sealed class PageMarkupComposerTests
{
    private static readonly ColorRgba Yellow = new(255, 214, 10, 255);
    private static readonly PdfPageGeometry Page = PdfPageGeometry.Letter;

    private static TextMarkupItem Highlight(RectD quad, ColorRgba? color = null) => new()
    {
        MarkupKind = TextMarkupKind.Highlight,
        Quads = [quad],
        Style = OverlayStyle.Default with { StrokeColor = color ?? Yellow, Opacity = 1 },
    };

    private static RectangleItem Box(RectD rect) => new() { Rect = rect, Style = OverlayStyle.Default with { StrokeWidth = 2 } };

    private static OverlaySceneGraph Graph(params OverlayItem[] items)
    {
        var graph = new OverlaySceneGraph(DocumentKind.Pdf);
        foreach (var item in items)
        {
            graph.Add(item);
        }

        return graph;
    }

    private static IReadOnlyList<OverlayPrimitive> Build(OverlaySceneGraph graph, bool dark, PdfPageGeometry? page = null)
        => OverlayGeometryBuilder.Default.BuildPage(graph, 0, OverlayRenderContext.ForPdfPage(page ?? Page, dark)).Primitives;

    [Fact]
    public void Plan_DarkAppearance_BlendsAllHighlightsUnderThePaintedMarkup_LikeTheCanvas()
    {
        var first = Highlight(new RectD(72, 700, 100, 12));
        var box = Box(new RectD(80, 690, 40, 40));
        var second = Highlight(new RectD(72, 600, 100, 12));

        var steps = PageMarkupComposer.Plan(Build(Graph(first, box, second), dark: true), isDarkAppearance: true);

        Assert.Equal(2, steps.Count);
        Assert.Equal([first.Id, second.Id], steps[0].Highlights.Select(h => h.ItemId!.Value));
        Assert.Empty(steps[0].Primitives);
        Assert.All(steps[1].Primitives, p => Assert.Equal(box.Id, p.ItemId));
        Assert.NotEmpty(steps[1].Primitives);
    }

    [Fact]
    public void Plan_LightPaper_KeepsTheDrawingOrder_AndLosesNothing()
    {
        var first = Highlight(new RectD(72, 700, 100, 12));
        var box = Box(new RectD(80, 690, 40, 40));
        var second = Highlight(new RectD(72, 600, 100, 12));
        var primitives = Build(Graph(first, box, second), dark: false);

        var steps = PageMarkupComposer.Plan(primitives, isDarkAppearance: false);

        Assert.Equal(3, steps.Count);
        Assert.Equal(first.Id, Assert.Single(steps[0].Highlights).ItemId);
        Assert.Equal(box.Id, steps[1].Primitives[0].ItemId);
        Assert.Equal(second.Id, Assert.Single(steps[2].Highlights).ItemId);
        Assert.Equal(primitives.Count, steps.Sum(s => s.Highlights.Count + s.Primitives.Count));
    }

    [Fact]
    public void Plan_Underline_IsPainted_AndNoMarkupPlansNothing()
    {
        var underline = Highlight(new RectD(72, 700, 100, 12)) with { MarkupKind = TextMarkupKind.Underline };

        Assert.Empty(Assert.Single(PageMarkupComposer.Plan(Build(Graph(underline), dark: true), true)).Highlights);
        Assert.Empty(PageMarkupComposer.Plan([], true));
    }

    /// <summary>The thumbnail band must be the canvas band: same colour source, same formula, at the mapped place.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public void BlendHighlights_Dark_GivesTheCanvasColour_OnRotatedPagesToo(int degrees)
    {
        var page = Page with { Rotation = (PageRotation)degrees };
        var item = Highlight(new RectD(100, 300, 300, 100));
        var size = page.DisplaySizePoints;
        var image = Paper((int)(size.Width / 4), (int)(size.Height / 4), 0x1C, 0x1C, 0x1E);
        var toPixels = PageMarkupComposer.GetDocumentToPixels(page, image.Width, image.Height);
        var step = Assert.Single(PageMarkupComposer.Plan(Build(Graph(item), true, page), true));

        PageMarkupComposer.BlendHighlights(image, step.Highlights, toPixels, isDarkAppearance: true);

        var inside = toPixels.Transform(new PointD(250, 350));
        var outside = toPixels.Transform(new PointD(250, 500));
        var source = DarkAwareHighlight.MapFill(Yellow);
        var alpha = Math.Round(255 * DarkAwareHighlight.FillOpacity) / 255.0;
        var pixel = image.GetPixel((int)inside.X, (int)inside.Y);
        Assert.Equal(255 * CanvasHighlightMath.ScreenEncoded(0x1C / 255.0, source.R / 255.0 * alpha), pixel[2], 0.51);
        Assert.Equal(255 * CanvasHighlightMath.ScreenEncoded(0x1C / 255.0, source.G / 255.0 * alpha), pixel[1], 0.51);
        Assert.Equal(255 * CanvasHighlightMath.ScreenEncoded(0x1E / 255.0, source.B / 255.0 * alpha), pixel[0], 0.51);
        Assert.Equal([0x1E, 0x1C, 0x1C, 0xFF], image.GetPixel((int)outside.X, (int)outside.Y).ToArray());
    }

    [Fact]
    public void BlendHighlights_Light_MultipliesLikeAPdfHighlight()
    {
        var item = Highlight(new RectD(100, 300, 300, 100));
        var image = Paper(153, 198, 255, 255, 255);
        var toPixels = PageMarkupComposer.GetDocumentToPixels(Page, image.Width, image.Height);
        var step = Assert.Single(PageMarkupComposer.Plan(Build(Graph(item), false), false));

        PageMarkupComposer.BlendHighlights(image, step.Highlights, toPixels, isDarkAppearance: false);

        var inside = toPixels.Transform(new PointD(250, 350));
        Assert.Equal([Yellow.B, Yellow.G, Yellow.R, 255], image.GetPixel((int)inside.X, (int)inside.Y).ToArray());
    }

    [Fact]
    public void Snapshot_ChangesWithEveryMarkupEdit_AndMatchesAgainAfterUndo()
    {
        var highlight = Highlight(new RectD(72, 700, 100, 12));
        var box = Box(new RectD(80, 400, 40, 40));
        var graph = Graph(highlight, box);
        var before = PageMarkupSnapshot.Capture(graph, 0);
        Assert.False(before.IsEmpty);

        graph.Replace(highlight with { Style = highlight.Style with { StrokeColor = ColorRgba.Black } });
        Assert.False(before.Matches(PageMarkupSnapshot.Capture(graph, 0)));
        graph.Replace(highlight);
        Assert.True(before.Matches(PageMarkupSnapshot.Capture(graph, 0)));

        graph.Replace(box.Translate(5, 0));
        Assert.False(before.Matches(PageMarkupSnapshot.Capture(graph, 0)));
        graph.Replace(box);

        graph.SetOrder([box.Id, highlight.Id]);
        Assert.False(before.Matches(PageMarkupSnapshot.Capture(graph, 0)));
        graph.SetOrder([highlight.Id, box.Id]);

        var added = Highlight(new RectD(72, 200, 100, 12));
        graph.Add(added);
        Assert.False(before.Matches(PageMarkupSnapshot.Capture(graph, 0)));
        graph.Remove(added.Id);
        Assert.True(before.Matches(PageMarkupSnapshot.Capture(graph, 0)));
    }

    [Fact]
    public void Snapshot_IgnoresPageIdentity_SoReorderedPagesKeepTheirThumbnails()
    {
        var highlight = Highlight(new RectD(72, 700, 100, 12));
        var before = PageMarkupSnapshot.Capture(Graph(highlight), 0);

        var moved = PageMarkupSnapshot.Capture(Graph(highlight with { PageIndex = 3, PageId = Guid.NewGuid(), Modified = DateTimeOffset.UnixEpoch }), 3);

        Assert.True(before.Matches(moved));
        Assert.False(before.Matches(PageMarkupSnapshot.Empty));
        Assert.False(before.Matches(null));
        Assert.True(PageMarkupSnapshot.Capture(null, 0).IsEmpty);
        Assert.True(PageMarkupSnapshot.Capture(Graph(highlight), 1).IsEmpty);
    }

    private static ImageFrameBuffer Paper(int width, int height, byte r, byte g, byte b)
    {
        var image = ImageFrameBuffer.Create(width, height, PixelFormatKind.Bgra8Premultiplied);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var pixel = image.GetPixel(x, y);
                (pixel[0], pixel[1], pixel[2], pixel[3]) = (b, g, r, 255);
            }
        }

        return image;
    }
}
