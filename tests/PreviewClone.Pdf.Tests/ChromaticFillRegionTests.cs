using System.Globalization;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Color;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Commands;
using PreviewClone.Pdf.Tests.TestSupport;

namespace PreviewClone.Pdf.Tests;

/// <summary>
/// M2-DESIGN §3 bucket 3: <c>GetImageRegionsAsync</c> also reports chromatic filled paths as
/// <see cref="ImageContentClass.ChromaticFill"/> regions with exact page-space outlines. Every fixture is generated here.
/// </summary>
public sealed class ChromaticFillRegionTests(PdfFixture fixture)
{
    private const string LightBlue = "0.659 0.816 0.878"; // #A8D0E0, the macOS reference diagram box
    private const string Orange = "0.8 0.53 0.2";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task LightBlueBoxWithDarkLabel_IsAChromaticFill_WithItsRectangleOutline()
    {
        var regions = await RegionsAsync(Page($"{LightBlue} rg 100 500 200 80 re f\nBT /F1 14 Tf 0 0 0 rg 150 530 Td (User Tools) Tj ET"));

        var region = Assert.Single(regions);
        Assert.Equal(ImageContentClass.ChromaticFill, region.Class);
        Assert.True(region.KeepsOriginalColors);
        Assert.False(region.IsPhoto);
        Assert.Equal(PdfFillRule.NonZero, region.FillRule);
        Assert.Null(region.Clip);
        var ring = Assert.Single(region.Outline!);
        AssertSameVertices(ring, (100, 500), (300, 500), (300, 580), (100, 580));
        Assert.True(region.Bounds.IsNear(new RectD(100, 500, 200, 80), 0.01), region.Bounds.ToString());
    }

    [Fact]
    public async Task NeutralBoxesStrokesAndTransparentFills_AreNotReported()
    {
        var content =
            "0.7 0.7 0.7 rg 100 500 200 80 re f\n" + // light grey box
            "0.36 0.38 0.38 rg 100 380 200 80 re f\n" + // VM grey (a hint of green, still neutral)
            "0.05 0.05 0.05 rg 100 260 200 80 re f\n" + // near-black box
            "0.2 0.4 0.9 RG 3 w 350 500 200 80 re S\n" + // stroked only
            "q /Faint gs 0.2 0.4 0.9 rg 350 380 200 80 re f Q"; // 30 % opaque
        var regions = await RegionsAsync(Page(content, "/ExtGState << /Faint << /ca 0.3 >> >>"));

        Assert.Empty(regions);
    }

    [Fact]
    public async Task PageSizedColouredBackgrounds_AreNotReported()
    {
        var regions = await RegionsAsync(Page($"{LightBlue} rg 0 0 612 792 re f\n1 0.93 0.35 rg 20 20 572 752 re f"));

        Assert.Empty(regions);
    }

    [Fact]
    public async Task TinyColouredBulletsAndRules_AreNotReported()
    {
        var regions = await RegionsAsync(Page("0.2 0.4 0.9 rg 100 100 6 6 re f\n0.8 0.2 0.2 rg 72 400 468 0.5 re f"));

        Assert.Empty(regions);
    }

    [Fact]
    public async Task CircleFill_HasAPolygonOutlineWithinHalfAPointOfTheCircle()
    {
        const double Cx = 300, Cy = 400, R = 50;
        var regions = await RegionsAsync(Page($"{Orange} rg {Circle(Cx, Cy, R)} f"));

        var region = Assert.Single(regions);
        var ring = Assert.Single(region.Outline!);
        Assert.True(ring.Count >= 16, $"only {ring.Count} vertices");
        for (var i = 0; i < ring.Count; i++)
        {
            var a = ring[i];
            var b = ring[(i + 1) % ring.Count];
            var mid = new PointD((a.X + b.X) / 2, (a.Y + b.Y) / 2);
            Assert.True(Math.Abs(Distance(a, Cx, Cy) - R) <= 0.5, $"vertex {a} is {Distance(a, Cx, Cy)} from the centre");
            Assert.True(Math.Abs(Distance(mid, Cx, Cy) - R) <= 0.5, $"edge midpoint {mid} is {Distance(mid, Cx, Cy)} from the centre");
        }

        var area = ChromaticFillClassifier.FillArea(region.Outline!, region.FillRule);
        Assert.True(Math.Abs(area - (Math.PI * R * R)) <= Math.PI * R * R * 0.005, $"area {area}");
        Assert.True(region.Bounds.IsNear(RectD.FromLTRB(Cx - R, Cy - R, Cx + R, Cy + R), 0.5), region.Bounds.ToString());
    }

    [Fact]
    public async Task EvenOddDonut_ReportsBothRings_AndTheEvenOddRule()
    {
        var regions = await RegionsAsync(Page($"{Orange} rg 100 100 200 200 re 150 150 100 100 re f*"));

        var region = Assert.Single(regions);
        Assert.Equal(PdfFillRule.EvenOdd, region.FillRule);
        Assert.Equal(2, region.Outline!.Count);
        Assert.True(Math.Abs(ChromaticFillClassifier.FillArea(region.Outline, region.FillRule) - 30000) < 1e-6);
    }

    [Fact]
    public async Task FillInsideARotatedForm_HasAPageSpaceOutline()
    {
        var bytes = Page("q 0.8660254 0.5 -0.5 0.8660254 300 300 cm /Fm1 Do Q", FormResource(out var addForm), addForm);

        var region = Assert.Single(await RegionsAsync(bytes));

        // Form content (10,10)-(90,40) shifted by the form /Matrix (5,5), then rotated 30° and moved to (300,300).
        Assert.Equal(ImageContentClass.ChromaticFill, region.Class);
        AssertSameVertices(Assert.Single(region.Outline!), Rotated(15, 15), Rotated(95, 15), Rotated(95, 45), Rotated(15, 45));

        // The /BBox cannot cut this fill, so any clip reported must contain it.
        Assert.True(region.Clip is null || region.Clip.Value.Contains(region.Bounds), $"clip {region.Clip}, bounds {region.Bounds}");
    }

    [Fact]
    public async Task FillCrossingTheBBoxOfARotatedForm_IsClippedToTheMappedBBox()
    {
        // The fill runs to x = 160 in form space, past the /BBox [0 0 100 50] (95..105 after the /Matrix shift).
        var bytes = Page("q 0.8660254 0.5 -0.5 0.8660254 300 300 cm /Fm1 Do Q", FormResource(out var addForm, "10 10 150 30 re f"), addForm);

        var region = Assert.Single(await RegionsAsync(bytes));

        AssertSameVertices(Assert.Single(region.Outline!), Rotated(15, 15), Rotated(165, 15), Rotated(165, 45), Rotated(15, 45));
        PointD[] bbox = [P(Rotated(5, 5)), P(Rotated(105, 5)), P(Rotated(105, 55)), P(Rotated(5, 55))];
        Assert.NotNull(region.Clip);
        Assert.True(region.Clip!.Value.IsNear(RectD.BoundingBox(bbox), 0.01), $"clip {region.Clip}");
        Assert.True(region.Clip.Value.Contains(region.Bounds), $"bounds {region.Bounds}");
    }

    [Fact]
    public async Task ClipAroundAFormObject_IsInheritedByItsChildren()
    {
        var bytes = Page("q 120 120 30 30 re W n q 1 0 0 1 100 100 cm /Fm1 Do Q Q", FormResource(out var addForm), addForm);

        var region = Assert.Single(await RegionsAsync(bytes));

        Assert.True(region.Clip!.Value.IsNear(new RectD(120, 120, 30, 30), 0.01), $"clip {region.Clip}");
        AssertSameVertices(Assert.Single(region.Outline!), (115, 115), (195, 115), (195, 145), (115, 145));
    }

    [Fact]
    public async Task ClippedImages_CarryTheirClip()
    {
        var bytes = Page("q 60 60 50 40 re W n q 100 0 0 80 50 50 cm /Im1 Do Q Q", ImageResource(out var addImage), addImage);

        var region = Assert.Single(await RegionsAsync(bytes));

        Assert.Equal(ImageContentClass.ContinuousTone, region.Class);
        Assert.True(region.Clip!.Value.IsNear(new RectD(60, 60, 50, 40), 0.01), $"clip {region.Clip}");
        Assert.True(region.Bounds.IsNear(new RectD(50, 50, 100, 80), 0.01), region.Bounds.ToString());
    }

    [Fact]
    public async Task FillInsideAScaledDownForm_IsTooSmallOnThePage()
    {
        var bytes = Page("q 0.05 0 0 0.05 100 100 cm /Fm1 Do Q", FormResource(out var addForm), addForm);

        Assert.Empty(await RegionsAsync(bytes));
    }

    [Fact]
    public async Task ClipPaths_BoundTheRegion_AndCanHideTooMuchOfTheFill()
    {
        var regions = await RegionsAsync(Page(
            "q 100 100 50 50 re W n 0.2 0.4 0.9 rg 100 100 200 200 re f Q\n" +
            "q 400 400 10 10 re W n 0.2 0.4 0.9 rg 400 400 150 150 re f Q"));

        var region = Assert.Single(regions);
        Assert.True(region.Clip!.Value.IsNear(new RectD(100, 100, 50, 50), 0.01), $"clip {region.Clip}");
        Assert.True(region.Bounds.IsNear(new RectD(100, 100, 50, 50), 0.01), region.Bounds.ToString());
        AssertSameVertices(Assert.Single(region.Outline!), (100, 100), (300, 100), (300, 300), (100, 300));
    }

    [Fact]
    public async Task ChromaticFills_AreCachedPerRevision_AndRecomputedAfterAStructuralEdit()
    {
        var document = await fixture.OpenAsync(Page($"{LightBlue} rg 100 500 200 80 re f"));
        var handle = fixture.Handle(document);

        var first = await handle.GetImageRegionsAsync(0, Ct);
        var second = await handle.GetImageRegionsAsync(0, Ct);
        await document.UndoStack.ExecuteAsync(new PdfInsertBlankPageCommand(document, fixture.Editor, 0, new SizeD(300, 400)), Ct);
        var blank = await handle.GetImageRegionsAsync(0, Ct);
        var moved = await handle.GetImageRegionsAsync(1, Ct);

        Assert.Same(first, second);
        Assert.Single(first);
        Assert.NotSame(first, blank);
        Assert.Empty(blank);
        var region = Assert.Single(moved);
        Assert.Equal(1, region.PageIndex);
        Assert.Equal(ImageContentClass.ChromaticFill, region.Class);
    }

    [Fact]
    public async Task ImagesAndFills_AreReportedTogetherInPaintingOrder()
    {
        var bytes = Page($"{LightBlue} rg 40 400 300 200 re f\nq 100 0 0 80 60 450 cm /Im1 Do Q", ImageResource(out var addImage), addImage);

        var regions = await RegionsAsync(bytes);

        Assert.Equal(2, regions.Count);
        Assert.Equal(ImageContentClass.ChromaticFill, regions[0].Class);
        Assert.Equal(ImageContentClass.ContinuousTone, regions[1].Class);
        Assert.Null(regions[1].Outline);
    }

    [Fact]
    public async Task PageWithMoreQualifyingFillsThanTheLimit_KeepsNone_ButKeepsItsPhotos()
    {
        // MaxChromaticFillsPerPage + 1 overlapping 16×16 orange boxes (each above the minimum area), plus a photo.
        var content = new System.Text.StringBuilder($"{Orange} rg\n");
        for (var i = 0; i <= Engine.NativeDocument.MaxChromaticFillsPerPage; i++)
        {
            content.Append(CultureInfo.InvariantCulture, $"{40 + ((i % 50) * 10)} {100 + ((i / 50) * 12)} 16 16 re f\n");
        }

        content.Append("q 100 0 0 80 60 650 cm /Im1 Do Q");
        var regions = await RegionsAsync(Page(content.ToString(), ImageResource(out var addImage), addImage));

        var photo = Assert.Single(regions);
        Assert.Equal(ImageContentClass.ContinuousTone, photo.Class);
    }

    [Fact]
    public async Task PageAtTheFillLimit_KeepsAllOfThem()
    {
        var content = new System.Text.StringBuilder($"{Orange} rg\n");
        for (var i = 0; i < Engine.NativeDocument.MaxChromaticFillsPerPage; i++)
        {
            content.Append(CultureInfo.InvariantCulture, $"{40 + ((i % 50) * 10)} {100 + ((i / 50) * 12)} 16 16 re f\n");
        }

        var regions = await RegionsAsync(Page(content.ToString()));

        Assert.Equal(Engine.NativeDocument.MaxChromaticFillsPerPage, regions.Count);
        Assert.All(regions, r => Assert.Equal(ImageContentClass.ChromaticFill, r.Class));
    }

    [Fact]
    public async Task OutlineAboveTheVertexLimit_IsSkipped_AndPagesAboveThePointBudgetKeepNoFills()
    {
        // One polygon just above the per-outline limit next to a plain box: only the box is kept.
        var tooDetailed = await RegionsAsync(Page($"{Orange} rg {Polygon(300, 400, 120, Engine.NativeDocument.MaxFillOutlinePoints + 1)} f\n{LightBlue} rg 40 40 100 60 re f"));
        var box = Assert.Single(tooDetailed);
        Assert.Equal(4, Assert.Single(box.Outline!).Count);

        // Polygons within the per-outline limit whose vertices together exceed the page budget: the page keeps none.
        var perPolygon = Engine.NativeDocument.MaxFillOutlinePoints - 10;
        var polygons = (Engine.NativeDocument.MaxChromaticFillPointsPerPage / perPolygon) + 1;
        var content = new System.Text.StringBuilder($"{Orange} rg\n");
        for (var i = 0; i < polygons; i++)
        {
            content.Append(Polygon(80 + ((i % 4) * 140), 120 + ((i / 4) * 140), 60, perPolygon)).Append(" f\n");
        }

        Assert.Empty(await RegionsAsync(Page(content.ToString())));
    }

    private async Task<IReadOnlyList<PdfImageRegion>> RegionsAsync(byte[] pdf)
        => await fixture.Handle(await fixture.OpenAsync(pdf)).GetImageRegionsAsync(0, Ct);

    /// <summary>One Letter page with Helvetica as /F1, optional extra resources and extra objects added before the page.</summary>
    private static byte[] Page(string content, string extraResources = "", Func<PdfByteBuilder, string>? addObjects = null)
    {
        var b = new PdfByteBuilder();
        var catalog = b.Reserve();
        var pages = b.Reserve();
        var font = b.Add(RedactionPdfs.HelveticaFont);
        var resources = addObjects is null ? extraResources : extraResources.Replace("{obj}", addObjects(b), StringComparison.Ordinal);
        var stream = b.Add(PdfByteBuilder.Stream(content));
        var page = b.Add($"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 612 792] /Contents {stream} 0 R /Resources << /Font << /F1 {font} 0 R >> {resources} >> >>");
        b.Set(pages, $"<< /Type /Pages /Kids [{page} 0 R] /Count 1 >>");
        b.Set(catalog, $"<< /Type /Catalog /Pages {pages} 0 R >>");
        return b.Build(catalog);
    }

    /// <summary>A form XObject /Fm1 (BBox 100×50, /Matrix translating by 5,5) holding an orange fill (default 80×30) and a label.</summary>
    private static string FormResource(out Func<PdfByteBuilder, string> addForm, string fill = "10 10 80 30 re f")
    {
        addForm = b =>
        {
            var formContent = $"{Orange} rg {fill} BT /F1 10 Tf 0 0 0 rg 20 20 Td (qm) Tj ET";

            // Object 3 is the page's Helvetica (see Page: catalog, pages, font are added first).
            return b.Add($"<< /Type /XObject /Subtype /Form /BBox [0 0 100 50] /Matrix [1 0 0 1 5 5] /Resources << /Font << /F1 3 0 R >> >> /Length {formContent.Length} >>\nstream\n{formContent}\nendstream").ToString(CultureInfo.InvariantCulture);
        };
        return "/XObject << /Fm1 {obj} 0 R >>";
    }

    /// <summary>A continuous-tone 32×32 photo XObject /Im1.</summary>
    private static string ImageResource(out Func<PdfByteBuilder, string> addImage)
    {
        addImage = b => b.Add(RedactionPdfs.ImageXObject(32, 32, "DeviceRGB", RedactionPdfs.PhotoPixels(32, 32))).ToString(CultureInfo.InvariantCulture);
        return "/XObject << /Im1 {obj} 0 R >>";
    }

    /// <summary>A circle as four cubic Béziers (the standard 0.5523 control distance).</summary>
    private static string Circle(double cx, double cy, double r)
    {
        var k = r * 0.5522847498;
        static string N(double v) => v.ToString("0.####", CultureInfo.InvariantCulture);
        return $"{N(cx + r)} {N(cy)} m "
            + $"{N(cx + r)} {N(cy + k)} {N(cx + k)} {N(cy + r)} {N(cx)} {N(cy + r)} c "
            + $"{N(cx - k)} {N(cy + r)} {N(cx - r)} {N(cy + k)} {N(cx - r)} {N(cy)} c "
            + $"{N(cx - r)} {N(cy - k)} {N(cx - k)} {N(cy - r)} {N(cx)} {N(cy - r)} c "
            + $"{N(cx + k)} {N(cy - r)} {N(cx + r)} {N(cy - k)} {N(cx + r)} {N(cy)} c h";
    }

    /// <summary>A regular polygon with <paramref name="vertices"/> straight edges (no curves, so flattening keeps every vertex).</summary>
    private static string Polygon(double cx, double cy, double r, int vertices)
    {
        var sb = new System.Text.StringBuilder(vertices * 18);
        for (var i = 0; i < vertices; i++)
        {
            var a = 2 * Math.PI * i / vertices;
            sb.Append(CultureInfo.InvariantCulture, $"{cx + (r * Math.Cos(a)):0.####} {cy + (r * Math.Sin(a)):0.####} {(i == 0 ? "m" : "l")} ");
        }

        return sb.Append('h').ToString();
    }

    private static PointD P((double X, double Y) p) => new(p.X, p.Y);

    /// <summary>Maps a point by the 30° rotation and (300, 300) translation the rotated-form fixtures use.</summary>
    private static (double X, double Y) Rotated(double x, double y) => ((0.8660254 * x) - (0.5 * y) + 300, (0.5 * x) + (0.8660254 * y) + 300);

    private static double Distance(PointD p, double cx, double cy) => Math.Sqrt(((p.X - cx) * (p.X - cx)) + ((p.Y - cy) * (p.Y - cy)));

    private static void AssertSameVertices(IReadOnlyList<PointD> ring, params (double X, double Y)[] expected)
    {
        Assert.Equal(expected.Length, ring.Count);
        foreach (var (x, y) in expected)
        {
            Assert.True(ring.Any(p => Math.Abs(p.X - x) < 0.01 && Math.Abs(p.Y - y) < 0.01), $"vertex ({x}, {y}) missing from [{string.Join(", ", ring)}]");
        }
    }
}
