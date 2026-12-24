using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using static PreviewClone.Core.Tests.ColorMath.ChromaticFillTests;

namespace PreviewClone.Core.Tests.ColorMath;

/// <summary>M2-DESIGN §3 bucket 3: the anti-aliased outline path of <see cref="PhotoMaskRasterizer"/>.</summary>
public sealed class ChromaticFillMaskTests
{
    [Fact]
    public void PixelAlignedSquareOutline_IsExact()
    {
        var mask = PhotoMaskRasterizer.Rasterize([Fill(Square(2, 2, 6, 6))], Matrix2D.Identity, 8, 8);
        for (var y = 0; y < 8; y++)
        {
            for (var x = 0; x < 8; x++)
            {
                var inside = x is >= 2 and < 6 && y is >= 2 and < 6;
                Assert.Equal(inside ? 255 : 0, mask.GetPixel(x, y)[0]);
            }
        }
    }

    [Fact]
    public void HalfCoveredPixels_AreAntiAliased_HorizontallyAndVertically()
    {
        var vertical = PhotoMaskRasterizer.Rasterize([Fill(Square(2.5, 0, 6, 4))], Matrix2D.Identity, 8, 4);
        Assert.Equal(128, vertical.GetPixel(2, 1)[0]);
        Assert.Equal(255, vertical.GetPixel(3, 1)[0]);
        Assert.Equal(0, vertical.GetPixel(1, 1)[0]);

        var horizontal = PhotoMaskRasterizer.Rasterize([Fill(Square(0, 2.5, 4, 6))], Matrix2D.Identity, 4, 8);
        Assert.Equal(128, horizontal.GetPixel(1, 2)[0]);
        Assert.Equal(255, horizontal.GetPixel(1, 3)[0]);
        Assert.Equal(0, horizontal.GetPixel(1, 1)[0]);
    }

    [Fact]
    public void TriangleOutline_CoverageSumsToItsArea_WithAntiAliasedEdges()
    {
        var mask = PhotoMaskRasterizer.Rasterize([Fill([new(1, 1), new(15, 1), new(1, 15)])], Matrix2D.Identity, 16, 16);
        var (sum, partial) = Measure(mask);

        TestSupport.Near(98.0, sum, 0.5);
        Assert.True(partial >= 12, $"expected anti-aliased hypotenuse pixels, got {partial}");
        Assert.Equal(255, mask.GetPixel(3, 3)[0]);
        Assert.Equal(0, mask.GetPixel(14, 14)[0]);
    }

    [Fact]
    public void CircleOutline_MatchesItsArea_AndCornersOutsideStayUncovered()
    {
        var mask = PhotoMaskRasterizer.Rasterize([Fill(Circle(16, 16, 12, 128))], Matrix2D.Identity, 32, 32);
        var (sum, _) = Measure(mask);

        TestSupport.Near(Math.PI * 144, sum, Math.PI * 144 * 0.01);
        Assert.Equal(255, mask.GetPixel(16, 16)[0]);
        Assert.Equal(0, mask.GetPixel(6, 6)[0]); // inside the bounding square, outside the circle
        Assert.Equal(0, mask.GetPixel(25, 25)[0]);
        Assert.Equal(0, mask.GetPixel(0, 0)[0]);
    }

    [Fact]
    public void Donut_EvenOddLeavesTheHole_NonZeroFillsItUnlessTheInnerRingIsReversed()
    {
        var outer = Square(0, 0, 12, 12);
        var inner = Square(4, 4, 8, 8);
        var reversed = inner.AsEnumerable().Reverse().ToArray();

        var evenOdd = PhotoMaskRasterizer.Rasterize([Fill([outer, inner], PdfFillRule.EvenOdd)], Matrix2D.Identity, 12, 12);
        var nonZero = PhotoMaskRasterizer.Rasterize([Fill([outer, inner], PdfFillRule.NonZero)], Matrix2D.Identity, 12, 12);
        var nonZeroReversed = PhotoMaskRasterizer.Rasterize([Fill([outer, reversed], PdfFillRule.NonZero)], Matrix2D.Identity, 12, 12);

        Assert.Equal(0, evenOdd.GetPixel(6, 6)[0]);
        Assert.Equal(255, evenOdd.GetPixel(2, 6)[0]);
        Assert.Equal(255, nonZero.GetPixel(6, 6)[0]);
        Assert.Equal(0, nonZeroReversed.GetPixel(6, 6)[0]);
        Assert.Equal(255, nonZeroReversed.GetPixel(2, 6)[0]);
        TestSupport.Near(128, Measure(evenOdd).Sum, 1e-6);
        TestSupport.Near(144, Measure(nonZero).Sum, 1e-6);
    }

    [Fact]
    public void ClipRect_LimitsOutlinesAndQuads()
    {
        var clip = RectD.FromLTRB(4, 4, 12, 12);
        var fill = Fill(Square(0, 0, 16, 16)) with { Clip = clip };
        var photo = PdfImageRegion.FromQuad(0, Square(0, 0, 16, 16), ImageContentClass.ContinuousTone) with { Clip = clip };

        foreach (var region in new[] { fill, photo })
        {
            var mask = PhotoMaskRasterizer.Rasterize([region], Matrix2D.Identity, 16, 16);
            Assert.Equal(255, mask.GetPixel(5, 5)[0]);
            Assert.Equal(255, mask.GetPixel(11, 11)[0]);
            Assert.Equal(0, mask.GetPixel(2, 2)[0]);
            Assert.Equal(0, mask.GetPixel(12, 12)[0]);
            TestSupport.Near(64, Measure(mask).Sum, 1e-6);
        }
    }

    [Fact]
    public void Mask_KeepsPhotosAndChromaticFills_ButNotOtherClasses()
    {
        PdfImageRegion[] regions =
        [
            PdfImageRegion.FromQuad(0, Square(0, 0, 4, 4), ImageContentClass.ContinuousTone),
            PdfImageRegion.FromQuad(0, Square(4, 0, 8, 4), ImageContentClass.Monochrome),
            Fill(Square(8, 0, 12, 4)),
        ];

        var mask = PhotoMaskRasterizer.Rasterize(regions, Matrix2D.Identity, 12, 4);

        Assert.Equal(255, mask.GetPixel(1, 1)[0]);
        Assert.Equal(0, mask.GetPixel(5, 1)[0]);
        Assert.Equal(255, mask.GetPixel(10, 1)[0]);
    }

    [Fact]
    public void PreserveChromaticFillsOff_KeepsOnlyPhotos()
    {
        var off = DarkAppearanceParameters.Default with { PreserveChromaticFills = false };
        var photo = PdfImageRegion.FromQuad(0, Square(0, 0, 4, 4), ImageContentClass.ContinuousTone);
        var fill = Fill(Square(4, 0, 8, 4));

        var mask = PhotoMaskRasterizer.Rasterize([photo, fill], Matrix2D.Identity, 8, 4, off);

        Assert.Equal(255, mask.GetPixel(1, 1)[0]);
        Assert.Equal(0, mask.GetPixel(5, 1)[0]);
        Assert.True(PhotoMaskRasterizer.IsKept(fill, DarkAppearanceParameters.Default));
        Assert.False(PhotoMaskRasterizer.IsKept(fill, off));
        Assert.True(PhotoMaskRasterizer.IsKept(photo, off));
    }

    [Fact]
    public void OutlinePath_UsesTheSamePageToTileTransformAsTheQuadPath()
    {
        // A rotated diamond in page points, rendered through a scale + offset (like a zoomed tile) and a y-flip.
        PointD[] diamond = [new(20, 6), new(30, 16), new(20, 26), new(10, 16)];
        var transform = Matrix2D.CreateScale(1.5, -1.5) * Matrix2D.CreateTranslation(-7, 44);
        var quad = PhotoMaskRasterizer.Rasterize([PdfImageRegion.FromQuad(0, diamond, ImageContentClass.ContinuousTone)], transform, 40, 40);
        var outline = PhotoMaskRasterizer.Rasterize([Fill(diamond)], transform, 40, 40);

        TestSupport.Near(Measure(quad).Sum, Measure(outline).Sum, 0.5);
        for (var i = 0; i < quad.Pixels.Length; i++)
        {
            Assert.True(Math.Abs(quad.Pixels[i] - outline.Pixels[i]) <= 9, $"pixel {i}: quad {quad.Pixels[i]}, outline {outline.Pixels[i]}");
        }
    }

    [Fact]
    public void AbuttingOutlines_LeaveNoSeam_InEitherDirection()
    {
        var columns = PhotoMaskRasterizer.Rasterize([Fill(Square(0, 0, 4.5, 4)), Fill(Square(4.5, 0, 8, 4))], Matrix2D.Identity, 8, 4);
        var rows = PhotoMaskRasterizer.Rasterize([Fill(Square(0, 0, 8, 2.3)), Fill(Square(0, 2.3, 8, 4))], Matrix2D.Identity, 8, 4);

        Assert.All(columns.Pixels, v => Assert.Equal(255, v));
        Assert.All(rows.Pixels, v => Assert.Equal(255, v));
    }

    [Fact]
    public void HugeOffTileOutlines_AreClippedToTheTile()
    {
        var mask = PhotoMaskRasterizer.Rasterize([Fill(Square(-1e7, -1e7, 1e7, 3.5))], Matrix2D.Identity, 8, 8);

        Assert.Equal(255, mask.GetPixel(0, 2)[0]);
        Assert.Equal(128, mask.GetPixel(7, 3)[0]);
        Assert.Equal(0, mask.GetPixel(4, 4)[0]);
    }

    [Fact]
    public void SnapRectangularFills_MatchesAPixelSnappedRectangleFill()
    {
        // 137.5..202.5 (65 px): outer 137..203 is one column too wide; equal half columns -> the right one is dropped.
        // 10.25..20.75 (10.5 px): outer 10..21 already has ceil(10.5) = 11 rows -> both partial rows are painted.
        PdfImageRegion[] regions = [Fill(Square(137.5, 10.25, 202.5, 20.75))];

        var snapped = PhotoMaskRasterizer.SnapRectangularFills(regions, Matrix2D.Identity);
        var mask = PhotoMaskRasterizer.Rasterize(snapped, Matrix2D.Identity, 210, 24);

        Assert.Equal(255, mask.GetPixel(137, 15)[0]);
        Assert.Equal(255, mask.GetPixel(201, 15)[0]);
        Assert.Equal(0, mask.GetPixel(202, 15)[0]);
        Assert.Equal(0, mask.GetPixel(136, 15)[0]);
        Assert.Equal(255, mask.GetPixel(150, 10)[0]);
        Assert.Equal(255, mask.GetPixel(150, 20)[0]);
        Assert.Equal(0, mask.GetPixel(150, 21)[0]);
        Assert.All(mask.Pixels, v => Assert.True(v is 0 or 255, $"snapped masks are hard-edged, got {v}"));
    }

    [Theory]
    [InlineData(2.7, 5.6, 3, 6)] // 2.9 px: outer 4 > ceil 3 -> the less covered left column (0.7 uncovered) is dropped
    [InlineData(2.2, 5.9, 2, 6)] // 3.7 px: outer 4 = ceil 4 -> kept
    [InlineData(2.2, 5.3, 2, 6)] // 3.1 px: outer 4 = ceil 4 -> kept
    [InlineData(2.4, 4.9, 2, 5)] // 2.5 px: outer 3 = ceil 3 -> kept
    [InlineData(2.3, 4.2, 2, 4)] // 1.9 px: outer 3 > ceil 2 -> the right column (0.8 uncovered) is dropped
    [InlineData(2.6, 4.5, 3, 5)] // 1.9 px: outer 3 > ceil 2 -> left column (0.6 uncovered) dropped
    public void SnapRectangularFills_TrimsTheLessCoveredColumn(double left, double right, int first, int end)
    {
        var mask = PhotoMaskRasterizer.Rasterize(PhotoMaskRasterizer.SnapRectangularFills([Fill(Square(left, 0, right, 2))], Matrix2D.Identity), Matrix2D.Identity, 8, 2);

        for (var x = 0; x < 8; x++)
        {
            Assert.Equal(x >= first && x < end ? 255 : 0, mask.GetPixel(x, 1)[0]);
        }
    }

    [Fact]
    public void SnapRectangularFills_WorksThroughAFlippedScaledTransform_AndSnapsClipsOutward()
    {
        // Page y-up -> tile y-down at 1.25 px/pt: the fill becomes x 0..12.5, y 7.5..20 (no trim needed) and the clip
        // (page 2..5) becomes x 2.5..6.25, y 13.75..17.5, snapped outward to x 2..7, y 13..18.
        var transform = Matrix2D.CreateScale(1.25, -1.25) * Matrix2D.CreateTranslation(0, 20);
        var region = Fill(Square(0, 0, 10, 10)) with { Clip = RectD.FromLTRB(2, 2, 5, 5) };

        var snapped = Assert.Single(PhotoMaskRasterizer.SnapRectangularFills([region], transform));
        var mask = PhotoMaskRasterizer.Rasterize([snapped], transform, 16, 24);

        Assert.Null(snapped.Clip);
        Assert.Equal(255, mask.GetPixel(2, 13)[0]);
        Assert.Equal(255, mask.GetPixel(6, 17)[0]);
        Assert.Equal(0, mask.GetPixel(7, 17)[0]);
        Assert.Equal(0, mask.GetPixel(2, 12)[0]);
        Assert.Equal(0, mask.GetPixel(2, 18)[0]);
        Assert.Empty(PhotoMaskRasterizer.SnapRectangularFills([Fill(Square(0, 0, 10, 10)) with { Clip = RectD.FromLTRB(20, 20, 30, 30) }], transform));
    }

    [Fact]
    public void SnapRectangularFills_LeavesCurvesRotatedRectanglesAndPhotosAlone()
    {
        PdfImageRegion[] regions =
        [
            Fill(Circle(16, 16, 8, 64)),
            Fill([new(10, 2), new(14, 6), new(10, 10), new(6, 6)]),
            PdfImageRegion.FromQuad(0, Square(0.5, 0.5, 3.5, 3.5), ImageContentClass.ContinuousTone),
            Fill([Square(0.5, 0.5, 9.5, 9.5), Square(2, 2, 4, 4)], PdfFillRule.EvenOdd),
        ];

        Assert.Same(regions, PhotoMaskRasterizer.SnapRectangularFills(regions, Matrix2D.Identity));
        Assert.Same(regions, PhotoMaskRasterizer.SnapRectangularFills(regions, Matrix2D.CreateRotation(30)));
    }

    private static PdfImageRegion Fill(PointD[] ring) => PdfImageRegion.FromOutline(0, [ring], PdfFillRule.NonZero);

    private static PdfImageRegion Fill(PointD[][] rings, PdfFillRule rule) => PdfImageRegion.FromOutline(0, rings, rule);

    private static (double Sum, int Partial) Measure(ImageFrameBuffer mask)
    {
        double sum = 0;
        var partial = 0;
        foreach (var v in mask.Pixels)
        {
            sum += v / 255.0;
            partial += v is > 0 and < 255 ? 1 : 0;
        }

        return (sum, partial);
    }
}
