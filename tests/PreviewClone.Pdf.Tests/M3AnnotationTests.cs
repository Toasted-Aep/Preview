using System.Text;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Engine;
using PreviewClone.Pdf.Syntax;
using PreviewClone.Pdf.Tests.TestSupport;
using static PreviewClone.Pdf.Tests.TestSupport.M3TestHelpers;

namespace PreviewClone.Pdf.Tests;

/// <summary>Signature stamps with vector appearances and borderless form-text FreeText (M3-DESIGN §1, §6, §7).</summary>
public sealed class M3AnnotationTests(PdfFixture fixture)
{
    private static readonly ColorRgba Navy = new(20, 40, 130, 255);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SignatureStamp_RoundTripsItsOutlinesColourAndIdentity()
    {
        var handle = fixture.Handle(await fixture.OpenStandardAsync());
        var signatureId = Guid.NewGuid();
        var record = SignatureRecord(signatureId, Signature(new PointD(150, 300)));

        await fixture.Editor.WriteAnnotationsAsync(handle, 0, [record], Ct);
        var (reopened, _) = await SaveAndReopenAsync(fixture, handle);
        var read = Assert.Single(await reopened.GetAnnotationsAsync(0, Ct), a => a.Kind == AnnotationKind.Stamp);

        Assert.True(read.IsSignatureStamp);
        Assert.Equal(record.Id, read.Id);
        Assert.Null(read.SignatureId); // the vault id is never written (it would link documents signed with it)
        var appearance = Assert.IsType<AnnotationVectorAppearance>(read.VectorAppearance);
        Assert.Equal(Navy, appearance.Fill);
        AssertSameOutlines(record.VectorAppearance!, appearance, 0.5);
        Assert.True(AnnotationRecordMatcher.SameContent(read, record), "an unchanged signature stamp must not be rewritten on the next save");
    }

    [Fact]
    public async Task SignatureStamp_IsDrawnByPdfium_WithHolesKept_AndHiddenOnTheCanvas()
    {
        var handle = fixture.Handle(await fixture.OpenStandardAsync());
        await fixture.Editor.WriteAnnotationsAsync(handle, 0, [SignatureRecord(Guid.NewGuid(), Signature(new PointD(150, 300)))], Ct);
        var (reopened, _) = await SaveAndReopenAsync(fixture, handle);

        var full = await RenderAsync(reopened, flags: PdfRenderFlags.Annotations);
        static bool IsNavy(byte b, byte g, byte r) => b > 100 && r < 60 && g < 80;
        Assert.True(Count(full, 152, 302, 168, 398, IsNavy) > 200, "the ring is not painted");
        Assert.Equal(0, Count(full, 175, 325, 225, 375, IsNavy)); // the hole stays empty (non-zero winding, reversed inner contour)
        Assert.True(Count(full, 245, 300, 300, 350, IsNavy) > 100, "the curved stroke is not painted");

        var canvas = await RenderAsync(reopened, flags: PdfRenderRequest.CanvasDisplayFlags);
        Assert.Equal(0, Count(canvas, 140, 290, 320, 410, IsNavy)); // the overlay paints signature items itself
    }

    [Fact]
    public async Task SignatureStamp_OnARotatedPage_GetsARectangleHoldingItsRotatedOutlines()
    {
        var handle = fixture.Handle(await fixture.OpenAsync(await TestPdfFactory.CreateAsync(fixture.Worker, new TestPage(612, 792, QuarterTurns: 1))));
        var rotate = Matrix2D.CreateRotation(90, new PointD(300, 400));
        var paths = Signature(new PointD(250, 350)).Select(c => c.Transform(rotate)).ToArray();
        var record = SignatureRecord(Guid.NewGuid(), paths) with { Bounds = new RectD(0, 0, 1, 1) };

        await fixture.Editor.WriteAnnotationsAsync(handle, 0, [record], Ct);
        var read = Assert.Single(await handle.GetAnnotationsAsync(0, Ct));

        var painted = AppearanceStreams.PaintedBounds(new AnnotationVectorAppearance(paths, Navy));
        Assert.True(read.Bounds.Left <= painted.Left + 0.01 && read.Bounds.Right >= painted.Right - 0.01
            && read.Bounds.Top <= painted.Top + 0.01 && read.Bounds.Bottom >= painted.Bottom - 0.01, $"{read.Bounds} does not hold {painted}");
        AssertSameOutlines(new AnnotationVectorAppearance(paths, Navy), read.VectorAppearance!, 0.5);
    }

    [Fact]
    public async Task FormText_RoundTripsFontSizeCombAndBorderlessness_AndIsDrawnPerCell()
    {
        var handle = fixture.Handle(await fixture.OpenStandardAsync());
        var record = FormText("80331", new RectD(100, 400, 150, 24)) with { CombCells = 5, FontSize = 14 };

        await fixture.Editor.WriteAnnotationsAsync(handle, 0, [record], Ct);
        var (reopened, bytes) = await SaveAndReopenAsync(fixture, handle);
        var read = Assert.Single(await reopened.GetAnnotationsAsync(0, Ct), a => a.Kind == AnnotationKind.FreeText);

        Assert.Equal(AnnotationPrivateMarkers.FormText, read.PrivateMarker);
        Assert.False(read.HasBorder);
        Assert.Equal(14, read.FontSize);
        Assert.Equal(5, read.CombCells);
        Assert.Equal("80331", read.Contents);
        Assert.True(AnnotationRecordMatcher.SameContent(read, record));

        var image = await RenderAsync(reopened, flags: PdfRenderFlags.Annotations);
        var cells = Enumerable.Range(0, 5).Select(c => Count(image, 100 + (c * 30) + 3, 402, 100 + (c * 30) + 27, 422, Dark)).ToArray();
        Assert.All(cells, ink => Assert.True(ink > 8, "every cell holds one digit: " + string.Join(',', cells)));
        Assert.Equal(0, Count(image, 99, 399, 251, 401, Dark)); // no frame along the bottom edge
        AssertAppearanceHasFontResources(bytes, null);
    }

    [Fact]
    public async Task FormText_EncodesCharactersOutsideWinAnsiThroughFontDifferences()
    {
        var handle = fixture.Handle(await fixture.OpenStandardAsync());
        await fixture.Editor.WriteAnnotationsAsync(handle, 0, [FormText("Gülşen Yılmaz", new RectD(100, 500, 220, 24))], Ct);
        var (reopened, bytes) = await SaveAndReopenAsync(fixture, handle);

        Assert.Equal("Gülşen Yılmaz", Assert.Single(await reopened.GetAnnotationsAsync(0, Ct)).Contents);
        AssertAppearanceHasFontResources(bytes, ["scedilla", "dotlessi"]);
        Assert.True(Count(await RenderAsync(reopened, flags: PdfRenderFlags.Annotations), 100, 500, 320, 524, Dark) > 80);
    }

    [Fact]
    public void AppearanceStreams_WriteLinesAsLineSegments_AndCurvesAsCubics()
    {
        var contour = new BezierContour(
        [
            CubicBezier.Line(new PointD(0, 0), new PointD(10, 0)),
            new CubicBezier(new PointD(10, 0), new PointD(14, 4), new PointD(14, 6), new PointD(10, 10)),
            CubicBezier.Line(new PointD(10, 10), new PointD(0, 0)),
        ]);

        var content = AppearanceStreams.VectorFill(new AnnotationVectorAppearance([contour], new ColorRgba(255, 0, 0, 255)));

        Assert.Equal("q 1 0 0 rg\n0 0 m\n10 0 l\n14 4 14 6 10 10 c\n0 0 l\nh\nf Q", content);
    }

    private static AnnotationRecord SignatureRecord(Guid signatureId, IReadOnlyList<BezierContour> paths)
    {
        var appearance = new AnnotationVectorAppearance(paths, Navy);
        return new AnnotationRecord(Guid.NewGuid(), AnnotationKind.Stamp, 0, AppearanceStreams.PaintedBounds(appearance).Inflate(1), Navy, null, 0, null, null, null, null, null, null, false)
        {
            VectorAppearance = appearance,
            PrivateMarker = AnnotationPrivateMarkers.Signature,
            SignatureId = signatureId,
        };
    }

    private static AnnotationRecord FormText(string text, RectD bounds)
        => new(Guid.NewGuid(), AnnotationKind.FreeText, 0, bounds, ColorRgba.Black, null, 1, text, null, null, null, null, null, false)
        {
            PrivateMarker = AnnotationPrivateMarkers.FormText,
            HasBorder = false,
        };

    /// <summary>A ring (outer square, reversed inner square) plus a curved stroke outline to the right of it.</summary>
    private static BezierContour[] Signature(PointD origin)
    {
        var (x, y) = (origin.X, origin.Y);
        var outer = BezierContour.FromPolygon([new(x, y), new(x + 100, y), new(x + 100, y + 100), new(x, y + 100)]);
        var inner = BezierContour.FromPolygon([new(x + 20, y + 20), new(x + 80, y + 20), new(x + 80, y + 80), new(x + 20, y + 80)]).Reverse();
        var curve = new BezierContour(
        [
            new CubicBezier(new(x + 100, y), new(x + 130, y + 60), new(x + 160, y + 60), new(x + 150, y)),
            CubicBezier.Line(new(x + 150, y), new(x + 100, y)),
        ]);
        return [outer, inner, curve];
    }

    private static void AssertSameOutlines(AnnotationVectorAppearance expected, AnnotationVectorAppearance actual, double tolerance)
    {
        Assert.Equal(expected.Paths.Count, actual.Paths.Count);
        for (var p = 0; p < expected.Paths.Count; p++)
        {
            var e = expected.Paths[p].Segments;
            var a = actual.Paths[p].Segments;
            Assert.Equal(e.Count, a.Count);
            for (var i = 0; i < e.Count; i++)
            {
                foreach (var (pe, pa) in new[] { (e[i].P0, a[i].P0), (e[i].P1, a[i].P1), (e[i].P2, a[i].P2), (e[i].P3, a[i].P3) })
                {
                    Assert.True(pe.DistanceTo(pa) <= tolerance, $"contour {p} segment {i}: {pe} vs {pa}");
                }
            }
        }
    }

    private static void AssertAppearanceHasFontResources(byte[] file, string[]? glyphs)
    {
        var reader = PdfFileReader.Open(file);
        var page = reader.GetPages()[0];
        var annot = Assert.Single(((PdfArray)reader.Resolve(page["Annots"])!).Items.Select(reader.ResolveDictionary), a => a?.GetName("Subtype") == "FreeText")!;
        var normal = Assert.IsType<PdfStream>(reader.Resolve(reader.ResolveDictionary(annot["AP"])!["N"]));
        var fonts = reader.ResolveDictionary(reader.ResolveDictionary(normal.Dictionary["Resources"])!["Font"])!;
        var font = reader.ResolveDictionary(fonts[AppearanceStreams.FontResourceName])!;
        Assert.Equal("Helvetica", font.GetName("BaseFont"));
        var content = Encoding.Latin1.GetString(PdfFilters.Decode(normal, reader.Resolve)!);
        Assert.Contains("/" + AppearanceStreams.FontResourceName, content, StringComparison.Ordinal);
        if (glyphs is not null)
        {
            var differences = (PdfArray)reader.Resolve(reader.ResolveDictionary(font["Encoding"])!["Differences"])!;
            var names = differences.Items.OfType<PdfName>().Select(n => n.Value).ToArray();
            Assert.All(glyphs, g => Assert.Contains(g, names));
        }
    }
}
