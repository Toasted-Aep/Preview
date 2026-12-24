using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Color;
using PreviewClone.Core.Commands;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Overlay.Geometry;
using PreviewClone.Overlay.Interaction;
using PreviewClone.Overlay.Model;
using static PreviewClone.Overlay.Tests.TestSupport;

namespace PreviewClone.Overlay.Tests;

/// <summary>Milestone 2: dark-aware highlights, Redaction Selection and glass capsule geometry.</summary>
public sealed class M2OverlayTests
{
    private static readonly ColorRgba Yellow = new(255, 214, 10, 255);

    [Fact]
    public void DarkAppearance_HighlightUsesMutedFillAndScreenBlend()
    {
        var item = Highlight(opacity: 0.8);
        var context = OverlayRenderContext.ForPdfPage(PdfPageGeometry.Letter, isDarkAppearance: true);

        var fill = Assert.IsType<PathPrimitive>(Assert.Single(OverlayGeometryBuilder.Default.BuildItem(item, context)));

        Assert.Equal(OverlayBlendHint.Screen, fill.Blend);
        Assert.Equal(0.8 * DarkAwareHighlight.FillOpacity, fill.Opacity, 9);
        Assert.Equal(DarkAwareHighlight.MapFill(Yellow), fill.Fill);
        Assert.Equal(item.Id, fill.ItemId);
    }

    [Fact]
    public void LightAppearance_HighlightKeepsMultiplyAndColour()
    {
        var item = Highlight(opacity: 0.8);

        var fill = Assert.IsType<PathPrimitive>(Assert.Single(OverlayGeometryBuilder.Default.BuildItem(item, OverlayRenderContext.ForPdfPage(PdfPageGeometry.Letter))));

        Assert.Equal(OverlayBlendHint.Multiply, fill.Blend);
        Assert.Equal(0.8, fill.Opacity, 9);
        Assert.Equal(Yellow, fill.Fill);
    }

    [Fact]
    public void DarkAwareFill_KeepsHueLowersChromaAndFixesLightness()
    {
        var original = ColorSpaces.ToOkLch(ColorSpaces.SrgbToOkLab(Yellow));

        var mapped = DarkAwareHighlight.MapFill(Yellow.WithAlpha(90));
        var lch = ColorSpaces.ToOkLch(ColorSpaces.SrgbToOkLab(mapped));

        Assert.Equal(255, mapped.A);
        Assert.Equal(DarkAwareHighlight.FillLightness, lch.L, 2);
        Assert.True(lch.C <= (original.C * DarkAwareHighlight.ChromaScale) + 0.01);
        Assert.True(lch.C > 0.03);
        Assert.True(OkLch.HueDistance(original.H, lch.H) < 3);
    }

    [Fact]
    public async Task RedactionSelection_GlyphRectsBecomeOneBoxPerLine_InOneUndoStep()
    {
        var pageId = Guid.NewGuid();
        var graph = PdfGraph();
        RectD[] glyphs =
        [
            new(100, 700, 8, 12), new(108, 700, 8, 12), new(120, 701, 30, 11), // line 1 (word gap 4 pt)
            new(100, 680, 40, 12), new(141, 680, 20, 12),                     // line 2
        ];
        var command = RedactionSelection.CreateCommand(graph, pageIndex: 2, pageId, glyphs);
        var stack = new UnifiedCommandStack();

        await stack.ExecuteAsync(command!, Ct);

        var items = graph.Items.OfType<StagedRedactionItem>().OrderBy(i => i.Rect.Y).ToArray();
        Assert.Equal(2, items.Length);
        Assert.Equal(new RectD(100, 680, 61, 12), items[0].Rect);
        Assert.Equal(new RectD(100, 700, 50, 12), items[1].Rect);
        Assert.All(items, i => Assert.Equal((2, (Guid?)pageId), (i.PageIndex, i.PageId)));
        Assert.All(items, i => Assert.Equal(ColorRgba.Black, i.Style.FillColor));
        Assert.Equal(RedactionSelection.UndoDescription, command!.Description);

        await stack.UndoAsync(Ct);
        Assert.Empty(graph.Items);
        await stack.RedoAsync(Ct);
        Assert.Equal(2, graph.Items.Count);
    }

    [Fact]
    public void RedactionSelection_ColumnsStaySeparateAndPaddingInflates()
    {
        RectD[] rects = [new(72, 500, 200, 12), new(320, 500, 200, 12)]; // 48 pt gap = 4 line heights

        var lines = RedactionSelection.MergeIntoLines(rects, padding: 1);

        Assert.Equal([new RectD(71, 499, 202, 14), new RectD(319, 499, 202, 14)], lines);
        Assert.Empty(RedactionSelection.MergeIntoLines([RectD.Empty, new RectD(1, 1, double.NaN, 3)]));
        Assert.Null(RedactionSelection.CreateCommand(PdfGraph(), 0, Guid.NewGuid(), []));
        Assert.Throws<ArgumentOutOfRangeException>(() => RedactionSelection.MergeIntoLines(rects, padding: -1));
    }

    [Fact]
    public async Task StagedRedactions_ResolvePageIdsAndEnumeratePerPage()
    {
        var pageIds = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var graph = PdfGraph(new StagedRedactionItem { Rect = new RectD(5, 5, 10, 10), PageIndex = 0, PageId = pageIds[0] });
        graph.PageIdResolver = i => i < pageIds.Length ? pageIds[i] : null;
        var command = RedactionSelection.CreateCommand(graph, [new TextSelectionQuads(1, null, [new RectD(10, 10, 50, 10)])]);
        await new UnifiedCommandStack().ExecuteAsync(command!, Ct);

        var byPage = graph.GetStagedRedactionsByPage();

        Assert.Equal([0, 1], byPage.Keys);
        var second = Assert.Single(byPage[1]);
        Assert.Equal(pageIds[1], second.PageId);
        Assert.Equal(new RectD(10, 10, 50, 10), second.BoundsInPagePoints);
        Assert.Equal(byPage[0], graph.GetStagedRedactions(0));
        Assert.Equal(2, graph.GetStagedRedactions().Count);
        Assert.Empty(graph.GetStagedRedactions(5));
    }

    [Fact]
    public void LoupeCapsule_FollowsTheDocumentToViewTransform()
    {
        var loupe = new LoupeItem { Center = new PointD(100, 50), Radius = 20 };
        var transform = Matrix2D.CreateScale(2) * Matrix2D.CreateTranslation(30, 40);

        var capsule = OverlayGlassGeometry.CreateLoupeCapsule(7, loupe, transform);

        Assert.NotNull(capsule);
        Assert.Equal(GlassCapsuleKind.Loupe, capsule.Kind);
        Assert.Equal(new RectD(190, 100, 80, 80), capsule.BoundsDips);
        Assert.Equal(40, capsule.EffectiveCornerRadius, 9);
        Assert.Null(OverlayGlassGeometry.CreateLoupeCapsule(7, loupe, Matrix2D.CreateScale(0)));
    }

    [Fact]
    public void LoupeCapsules_HaveStableUniqueIdsAndAreCulledToTheViewport()
    {
        var a = new LoupeItem { Center = new PointD(100, 100), Radius = 30 };
        var b = new LoupeItem { Center = new PointD(5000, 5000), Radius = 30 };
        var graph = ImageGraph(a, b, new RectangleItem { Rect = new RectD(0, 0, 10, 10) });
        var mapper = ImageMapper(zoom: 1.5);
        var used = new HashSet<int> { OverlayGlassGeometry.GetLoupeCapsuleId(a.Id) };

        var all = OverlayGlassGeometry.CreateLoupeCapsules(graph, 0, mapper);
        var visible = OverlayGlassGeometry.CreateLoupeCapsules(graph, 0, mapper, new RectD(0, 0, 800, 600), used);

        Assert.Equal(2, all.Count);
        Assert.Equal(OverlayGlassGeometry.GetLoupeCapsuleId(a.Id), all[0].Id);
        Assert.True(all[0].Id >= OverlayGlassGeometry.LoupeCapsuleIdBase);
        var expected = mapper.ToScreen(a.Bounds);
        Assert.Equal(expected.X, all[0].BoundsDips.X, 6);
        Assert.Equal(expected.Y, all[0].BoundsDips.Y, 6);
        Assert.Equal(expected.Width, all[0].BoundsDips.Width, 6);
        Assert.Equal(expected.Height, all[0].BoundsDips.Height, 6);
        var only = Assert.Single(visible);
        Assert.NotEqual(OverlayGlassGeometry.GetLoupeCapsuleId(a.Id), only.Id); // probed past the taken id
        Assert.Contains(only.Id, used);
    }

    [Fact]
    public void MarkupPill_IsCentredInTheMarkupRowAsAFullCapsule()
    {
        var bounds = OverlayGlassGeometry.LayoutMarkupPill(canvasWidthDips: 1000, pillWidthDips: 600, rowTopDips: 52);

        var capsule = OverlayGlassGeometry.CreateMarkupPill(3, bounds, isAccentFilled: true);

        Assert.Equal(new RectD(200, 58, 600, 32), bounds);
        Assert.Equal(GlassCapsuleKind.MarkupPill, capsule.Kind);
        Assert.Equal(OverlayGlassGeometry.MarkupPillCornerRadiusDips, capsule.CornerRadius);
        Assert.True(capsule.IsAccentFilled);
    }

    private static TextMarkupItem Highlight(double opacity)
        => new()
        {
            MarkupKind = TextMarkupKind.Highlight,
            Quads = [new RectD(72, 700, 120, 12)],
            Style = OverlayStyle.Default with { StrokeColor = Yellow, Opacity = opacity },
        };
}
