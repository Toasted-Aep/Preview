using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Geometry;
using PreviewClone.Overlay.Geometry;
using PreviewClone.Overlay.Model;

namespace PreviewClone.Overlay.Tests.Geometry;

/// <summary>Extraction of dark-aware highlight fills for the canvas screen pass (<see cref="DarkHighlightFill"/>, M2).</summary>
public sealed class DarkHighlightFillTests
{
    private static readonly ColorRgba Yellow = new(255, 214, 10, 255);

    private static TextMarkupItem Highlight(double opacity, params RectD[] quads)
        => new()
        {
            MarkupKind = TextMarkupKind.Highlight,
            Quads = quads,
            Style = OverlayStyle.Default with { StrokeColor = Yellow, Opacity = opacity },
        };

    [Fact]
    public void DarkTextHighlight_YieldsOneQuadPerLine_WithOpacityInTheAlpha()
    {
        var item = Highlight(0.8, new RectD(72, 700, 120, 12), new RectD(72, 686, 90, 12));
        var context = OverlayRenderContext.ForPdfPage(PdfPageGeometry.Letter, isDarkAppearance: true);
        var primitive = Assert.Single(OverlayGeometryBuilder.Default.BuildItem(item, context));

        Assert.True(DarkHighlightFill.TryCreate(primitive, out var fill));

        Assert.Equal(item.Id, fill.ItemId);
        Assert.Equal(2, fill.Quads.Count);
        Assert.Equal(new RectD(72, 700, 120, 12), fill.Quads[0].Bounds);
        Assert.Equal(new RectD(72, 686, 90, 12), fill.Quads[1].Bounds);
        var mapped = DarkAwareHighlight.MapFill(Yellow);
        Assert.Equal((mapped.R, mapped.G, mapped.B), (fill.Color.R, fill.Color.G, fill.Color.B));
        Assert.Equal((byte)Math.Round(255 * 0.8 * DarkAwareHighlight.FillOpacity), fill.Color.A);
        Assert.True(DarkHighlightFill.IsCanvasComposited(primitive));
    }

    [Fact]
    public void LightAppearanceHighlight_IsNotCanvasComposited()
    {
        var item = Highlight(1, new RectD(72, 700, 120, 12));
        var primitive = Assert.Single(OverlayGeometryBuilder.Default.BuildItem(item, OverlayRenderContext.ForPdfPage(PdfPageGeometry.Letter)));

        Assert.False(DarkHighlightFill.TryCreate(primitive, out var fill));
        Assert.Null(fill);
    }

    [Fact]
    public void UnderlineAndStrikeOut_InDarkAppearance_StayOverlayDrawn()
    {
        var context = OverlayRenderContext.ForPdfPage(PdfPageGeometry.Letter, isDarkAppearance: true);
        foreach (var kind in new[] { TextMarkupKind.Underline, TextMarkupKind.StrikeOut })
        {
            var item = Highlight(1, new RectD(72, 700, 120, 12)) with { MarkupKind = kind };
            Assert.All(OverlayGeometryBuilder.Default.BuildItem(item, context), p => Assert.False(DarkHighlightFill.IsCanvasComposited(p)));
        }
    }

    [Fact]
    public void NonQuadOrStrokedOrEvenOddFills_StayOverlayDrawn()
    {
        var ellipse = new PathPrimitive(new OverlayPathBuilder().AddEllipse(new RectD(0, 0, 10, 10)).Build()) { Fill = Yellow, Blend = OverlayBlendHint.Screen };
        var stroked = new PathPrimitive(new OverlayPathBuilder().AddRectangle(new RectD(0, 0, 10, 10)).Build())
        {
            Fill = Yellow,
            Blend = OverlayBlendHint.Screen,
            Stroke = new OverlayStroke(Yellow, 1, []),
        };
        var evenOdd = new PathPrimitive(new OverlayPathBuilder().AddRectangle(new RectD(0, 0, 10, 10)).Build(PathFillRule.EvenOdd)) { Fill = Yellow, Blend = OverlayBlendHint.Screen };
        var open = new PathPrimitive(new OverlayPathBuilder().MoveTo(new PointD(0, 0)).LineTo(new PointD(4, 0)).LineTo(new PointD(4, 4)).LineTo(new PointD(0, 4)).Build())
        {
            Fill = Yellow,
            Blend = OverlayBlendHint.Screen,
        };
        var concave = new PathPrimitive(new OverlayPathBuilder().AddPolyline([new PointD(0, 0), new PointD(10, 0), new PointD(2, 2), new PointD(0, 10)], closed: true).Build())
        {
            Fill = Yellow,
            Blend = OverlayBlendHint.Screen,
        };
        var normal = new PathPrimitive(new OverlayPathBuilder().AddRectangle(new RectD(0, 0, 10, 10)).Build()) { Fill = Yellow };

        Assert.False(DarkHighlightFill.IsCanvasComposited(ellipse));
        Assert.False(DarkHighlightFill.IsCanvasComposited(stroked));
        Assert.False(DarkHighlightFill.IsCanvasComposited(evenOdd));
        Assert.False(DarkHighlightFill.IsCanvasComposited(open));
        Assert.False(DarkHighlightFill.IsCanvasComposited(concave));
        Assert.False(DarkHighlightFill.IsCanvasComposited(normal));
    }

    [Fact]
    public void RotatedQuads_AreAccepted_AndDegenerateLinesDropped()
    {
        var rotation = Matrix2D.CreateRotation(25, new PointD(5, 5));
        var path = new OverlayPathBuilder()
            .AddPolyline(QuadD.FromRect(new RectD(0, 0, 10, 4)).Transform(rotation).ToArray(), closed: true)
            .AddPolyline([new PointD(0, 0), new PointD(5, 0), new PointD(10, 0), new PointD(2, 0)], closed: true)
            .Build();
        var primitive = new PathPrimitive(path) { Fill = Yellow, Blend = OverlayBlendHint.Screen, Opacity = 0.5 };

        Assert.True(DarkHighlightFill.TryCreate(primitive, out var fill));

        var quad = Assert.Single(fill.Quads);
        Assert.Equal(QuadD.FromRect(new RectD(0, 0, 10, 4)).Transform(rotation).Bounds, quad.Bounds);
        Assert.Equal(128, fill.Color.A);
    }

    [Fact]
    public void Transform_MapsEveryQuad()
    {
        var fill = new DarkHighlightFill(Guid.NewGuid(), [QuadD.FromRect(new RectD(0, 0, 2, 1)), QuadD.FromRect(new RectD(4, 4, 1, 1))], Yellow);

        var moved = fill.Transform(Matrix2D.CreateScale(2) * Matrix2D.CreateTranslation(10, 20));

        Assert.Equal(new RectD(10, 20, 4, 2), moved.Quads[0].Bounds);
        Assert.Equal(new RectD(18, 28, 2, 2), moved.Quads[1].Bounds);
        Assert.Equal(fill.ItemId, moved.ItemId);
        Assert.Equal(fill.Color, moved.Color);
    }
}
