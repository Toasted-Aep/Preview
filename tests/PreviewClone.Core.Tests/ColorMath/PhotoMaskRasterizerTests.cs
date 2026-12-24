using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Tests.ColorMath;

public sealed class PhotoMaskRasterizerTests
{
    [Fact]
    public void PixelAlignedRectangle_GivesFullInsideAndEmptyOutside()
    {
        var mask = PhotoMaskRasterizer.Rasterize([Rect(2, 2, 6, 6)], Matrix2D.Identity, 8, 8);
        Assert.Equal(PixelFormatKind.Gray8, mask.Format);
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
    public void HalfCoveredPixels_AreAntiAliased()
    {
        var mask = PhotoMaskRasterizer.Rasterize([Rect(2.5, 0, 6, 4)], Matrix2D.Identity, 8, 4);
        Assert.Equal(128, mask.GetPixel(2, 1)[0]);
        Assert.Equal(255, mask.GetPixel(3, 1)[0]);
        Assert.Equal(0, mask.GetPixel(1, 1)[0]);
    }

    [Fact]
    public void RotatedQuad_CoverageSumsToItsArea_WithIntermediateEdgeValues()
    {
        PointD[] diamond = [new(8, 3), new(13, 8), new(8, 13), new(3, 8)];
        var mask = PhotoMaskRasterizer.Rasterize([PdfImageRegion.FromQuad(0, diamond, ImageContentClass.ContinuousTone)], Matrix2D.Identity, 16, 16);
        double sum = 0;
        var partial = 0;
        foreach (var v in mask.Pixels)
        {
            sum += v / 255.0;
            partial += v is > 0 and < 255 ? 1 : 0;
        }

        TestSupport.Near(50.0, sum, 0.3);
        Assert.True(partial >= 16, $"expected anti-aliased edge pixels, got {partial}");
        Assert.Equal(255, mask.GetPixel(8, 8)[0]);
    }

    [Fact]
    public void NonPhotoRegions_AreIgnored()
    {
        var regions = new[]
        {
            Rect(0, 0, 4, 4, ImageContentClass.Bilevel),
            Rect(0, 0, 4, 4, ImageContentClass.Monochrome),
            Rect(0, 0, 4, 4, ImageContentClass.Unknown),
        };
        var mask = PhotoMaskRasterizer.Rasterize(regions, Matrix2D.Identity, 4, 4);
        Assert.All(mask.Pixels, v => Assert.Equal(0, v));
    }

    [Fact]
    public void AbuttingStrips_LeaveNoSeam()
    {
        var mask = PhotoMaskRasterizer.Rasterize([Rect(0, 0, 4.5, 4), Rect(4.5, 0, 8, 4)], Matrix2D.Identity, 8, 4);
        Assert.All(mask.Pixels, v => Assert.Equal(255, v));
    }

    [Fact]
    public void PageToTileTransform_IsApplied_AndOffTileGeometryIsClipped()
    {
        // Page points (0..10) scaled ×2 then shifted by -16: only the last 4 px of the quad land in the 8×8 tile.
        var transform = Matrix2D.CreateScale(2) * Matrix2D.CreateTranslation(-16, -16);
        var mask = PhotoMaskRasterizer.Rasterize([Rect(0, 0, 10, 10)], transform, 8, 8);
        Assert.Equal(255, mask.GetPixel(3, 3)[0]);
        Assert.Equal(0, mask.GetPixel(4, 4)[0]);
        Assert.Equal(0, mask.GetPixel(7, 0)[0]);
    }

    private static PdfImageRegion Rect(double l, double t, double r, double b, ImageContentClass cls = ImageContentClass.ContinuousTone)
        => PdfImageRegion.FromQuad(0, [new(l, t), new(r, t), new(r, b), new(l, b)], cls);
}
