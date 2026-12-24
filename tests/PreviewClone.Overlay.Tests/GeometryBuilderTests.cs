using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Geometry;
using PreviewClone.Overlay.Geometry;
using PreviewClone.Overlay.Handles;
using PreviewClone.Overlay.Interaction;
using PreviewClone.Overlay.Model;
using static PreviewClone.Overlay.Tests.TestSupport;

namespace PreviewClone.Overlay.Tests;

public sealed class GeometryBuilderTests
{
    private static readonly OverlayRenderContext ImageContext = OverlayRenderContext.ForImage(800, 600);
    private static readonly OverlayRenderContext PdfContext = OverlayRenderContext.ForPdfPage(PdfPageGeometry.Letter);

    [Fact]
    public void Rectangle_ProducesClosedPathWithStyleFillStrokeAndShadow()
    {
        var style = OverlayStyle.Default with { StrokeWidth = 3, FillColor = ColorRgba.White, Opacity = 0.5, HasShadow = true, Dash = DashStyle.Dash };
        var rect = new RectangleItem { Rect = new RectD(10, 20, 100, 50), Style = style };

        var path = Assert.IsType<PathPrimitive>(Assert.Single(OverlayGeometryBuilder.Default.BuildItem(rect, ImageContext)));

        Assert.Equal(
            new[] { PathSegmentKind.MoveTo, PathSegmentKind.LineTo, PathSegmentKind.LineTo, PathSegmentKind.LineTo, PathSegmentKind.Close },
            path.Path.Segments.Select(s => s.Kind).ToArray());
        Near(new RectD(10, 20, 100, 50), path.Path.GetBounds());
        Assert.Equal(ColorRgba.White, path.Fill);
        Assert.Equal(3, path.Stroke!.Width);
        Assert.NotEmpty(path.Stroke.DashArray);
        Assert.Equal(0.5, path.Opacity);
        Assert.True(path.HasShadow);
        Assert.Equal(rect.Id, path.ItemId);
    }

    [Fact]
    public void Arrows_DrawShaftAndHeadsAndCurvedShaftUsesQuadratic()
    {
        var straight = new ArrowItem { Start = new PointD(0, 0), End = new PointD(100, 0), StartHead = ArrowHeadStyle.Bar };
        var curved = new ArrowItem { Start = new PointD(0, 0), End = new PointD(100, 0), Control = new PointD(50, 40) };

        var parts = OverlayGeometryBuilder.Default.BuildItem(straight, ImageContext).Cast<PathPrimitive>().ToArray();
        var curvedShaft = (PathPrimitive)OverlayGeometryBuilder.Default.BuildItem(curved, ImageContext)[0];

        Assert.Equal(3, parts.Length);
        Assert.Null(parts[0].Fill);
        Assert.Equal(straight.Style.StrokeColor, parts[1].Fill);
        Near(new PointD(100, 0), parts[1].Path.Segments[0].Point);
        Assert.Null(parts[2].Fill);
        Assert.Contains(curvedShaft.Path.Segments, s => s.Kind == PathSegmentKind.QuadTo);
    }

    [Fact]
    public void SelectionChrome_IsInScreenPixelsWithBlueBoundsAndGreenParametricGlyphs()
    {
        var mapper = ImageMapper(zoom: 2);
        var rounded = new RoundedRectangleItem { Rect = new RectD(10, 10, 100, 50), CornerRadius = 10 };
        var graph = ImageGraph(rounded);
        graph.Selection.Select(rounded.Id);

        var drawing = OverlayGeometryBuilder.Default.BuildSelectionChrome(graph, Resolver(mapper));

        Assert.Equal(OverlayDrawingSpace.Screen, drawing.Space);
        var outline = Assert.IsType<PathPrimitive>(drawing.Primitives[0]);
        Near(new RectD(20, 20, 200, 100), outline.Path.GetBounds());
        var glyphs = drawing.Primitives.OfType<HandleGlyph>().ToArray();
        Assert.Equal(9, glyphs.Length);
        Assert.Equal(8, glyphs.Count(g => g.Kind == HandleKind.Bounds && g.Fill == OverlayHandle.BoundsColor));
        var green = Assert.Single(glyphs, g => g.Kind == HandleKind.Parametric);
        Assert.Equal(OverlayHandle.ParametricColor, green.Fill);
        Near(new PointD(220, 120), glyphs.Single(g => g.Role == HandleRole.BottomRight).Position);
        Assert.All(glyphs, g => Assert.Equal(OverlayGeometryBuilder.HandleGlyphSize, g.Size));
    }

    [Fact]
    public void SpecialItems_MaskLoupeRedactionAndHighlight()
    {
        var builder = OverlayGeometryBuilder.Default;

        var mask = (PathPrimitive)Assert.Single(builder.BuildItem(new HighlightMaskItem { Rect = new RectD(100, 100, 50, 50), DimOpacity = 0.5 }, ImageContext));
        var loupe = builder.BuildItem(new LoupeItem { Center = new PointD(50, 50), Radius = 30, Magnification = 3 }, ImageContext);
        var redaction = builder.BuildItem(new StagedRedactionItem { Rect = new RectD(0, 0, 120, 30) }, ImageContext).Cast<PathPrimitive>().ToArray();
        var flattenedRedaction = builder.BuildItem(new StagedRedactionItem { Rect = new RectD(0, 0, 120, 30) }, ImageContext with { ShowRedactionHatch = false });
        var highlight = (PathPrimitive)Assert.Single(builder.BuildItem(new TextMarkupItem { Quads = [new RectD(0, 0, 50, 10)] }, ImageContext));

        Assert.Equal(PathFillRule.EvenOdd, mask.Path.FillRule);
        Assert.Equal(2, mask.Path.FigureCount);
        Near(new RectD(0, 0, 800, 600), mask.Path.GetBounds());
        Assert.Equal(128, mask.Fill!.Value.A);
        var magnifier = Assert.IsType<MagnifierPrimitive>(loupe[0]);
        Near(10, magnifier.SourceRadius);
        Assert.IsType<PathPrimitive>(loupe[1]);
        Assert.Equal(ColorRgba.Black, redaction[0].Fill);
        Assert.Equal(2, redaction.Length);
        Assert.True(redaction[1].Path.FigureCount > 3);
        Assert.Single(flattenedRedaction);
        Assert.Equal(OverlayBlendHint.Multiply, highlight.Blend);
    }

    [Fact]
    public void Ink_UniformPressureIsStrokedAndVariablePressureIsAFilledRibbon()
    {
        var uniform = FreehandItem.FromStroke([new InkPoint(0, 0), new InkPoint(50, 0), new InkPoint(50, 50)]);
        var pressured = FreehandItem.FromStroke([new InkPoint(0, 0, 0.1), new InkPoint(50, 0, 0.9), new InkPoint(50, 50, 0.5)]);

        var stroked = (PathPrimitive)Assert.Single(OverlayGeometryBuilder.Default.BuildItem(uniform, ImageContext));
        var ribbon = (PathPrimitive)Assert.Single(OverlayGeometryBuilder.Default.BuildItem(pressured, ImageContext));

        Assert.Equal(uniform.Style.StrokeWidth, stroked.Stroke!.Width);
        Assert.Null(stroked.Fill);
        Assert.Null(ribbon.Stroke);
        Assert.Equal(pressured.Style.StrokeColor, ribbon.Fill);
        Assert.Equal(PathFillRule.NonZero, ribbon.Path.FillRule);
        Assert.Equal(5, ribbon.Path.FigureCount);
        double Half(double pressure) => pressured.Style.StrokeWidth * OverlayGeometryBuilder.PressureWidthFactor(pressure) / 2;
        Near(RectD.FromLTRB(-Half(0.1), -Half(0.9), 50 + Half(0.9), 50 + Half(0.5)), ribbon.Path.GetBounds(), 0.1);
    }

    [Fact]
    public void TextBox_OnPdfPageLaysOutFromTheVisualTopLeft()
    {
        var box = new TextBoxItem { Rect = new RectD(100, 600, 200, 50), Text = "Hi", FontSize = 20, TextColor = ColorRgba.MarkupRed };
        var rotated = box with { TextRotationDegrees = 90 };

        var text = OverlayGeometryBuilder.Default.BuildItem(box, PdfContext).OfType<TextPrimitive>().Single();
        var turned = OverlayGeometryBuilder.Default.BuildItem(rotated, PdfContext).OfType<TextPrimitive>().Single();
        var onImage = OverlayGeometryBuilder.Default.BuildItem(box, ImageContext).OfType<TextPrimitive>().Single();

        Assert.Equal("Hi", text.PlainText);
        Assert.Equal(ColorRgba.MarkupRed, text.Runs[0].Color);
        Assert.Equal(new SizeD(200, 50), text.LayoutSize);
        Near(new PointD(100, 650), text.LocalToSpace.Transform(new PointD(0, 0)));
        Near(new PointD(300, 600), text.LocalToSpace.Transform(new PointD(200, 50)));
        Near(new PointD(100, 600), onImage.LocalToSpace.Transform(new PointD(0, 0)));
        Assert.Equal(new SizeD(50, 200), turned.LayoutSize);
        Near(box.Rect.Center, turned.LocalToSpace.Transform(new PointD(25, 100)));
    }

    [Fact]
    public void Preview_MapsPendingItemToScreenAndDrawsMarquee()
    {
        var mapper = ImageMapper(zoom: 2);
        var pending = new RectangleItem { Rect = new RectD(10, 10, 20, 20) };

        var drawing = OverlayGeometryBuilder.Default.BuildPreview(new OverlayToolPreview(pending, 0, new RectD(0, 0, 5, 5)), Resolver(mapper), ImageContext);

        Assert.Equal(2, drawing.Primitives.Count);
        var shape = (PathPrimitive)drawing.Primitives[0];
        Near(new RectD(20, 20, 40, 40), shape.Path.GetBounds());
        Assert.Equal(pending.Style.StrokeWidth * 2, shape.Stroke!.Width, 6);
        Near(new RectD(0, 0, 5, 5), ((PathPrimitive)drawing.Primitives[1]).Path.GetBounds());
    }

    [Fact]
    public void BuildItems_CoversEveryItemKindInZOrder()
    {
        var items = AllItemKinds();

        var drawing = OverlayGeometryBuilder.Default.BuildItems(items, ImageContext);

        Assert.Equal(OverlayDrawingSpace.Document, drawing.Space);
        var owners = drawing.Primitives.Select(p => p.ItemId!.Value).Distinct().ToArray();
        Assert.Equal(items.Select(i => i.Id).ToArray(), owners);
        Assert.Contains(drawing.Primitives.OfType<TextPrimitive>(), t => t.PlainText.Contains("Note body", StringComparison.Ordinal));
    }
}
