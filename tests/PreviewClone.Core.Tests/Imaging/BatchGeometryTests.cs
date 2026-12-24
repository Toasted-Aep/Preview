using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Tests.Imaging;

/// <summary>Batch resize factors and the pixel transforms markup follows through raster edits.</summary>
public sealed class BatchGeometryTests
{
    private static AdjustSizeResult Result(int w, int h)
        => new(w, h, 72, 72, w / 72.0, h / 72.0, (long)w * h * 4, w, h, LengthUnit.Pixels);

    [Fact]
    public void ScaleLikeReference_KeepsEachImagesAspect()
    {
        // 50 % computed for a 4000x3000 landscape reference, applied to a 1080x1920 portrait.
        var half = Result(2000, 1500);
        Assert.Equal((2000, 1500), AdjustSizeCalculator.ScaleLikeReference(half, 4000, 3000, 4000, 3000));
        Assert.Equal((540, 960), AdjustSizeCalculator.ScaleLikeReference(half, 4000, 3000, 1080, 1920));
        Assert.Equal((1, 1), AdjustSizeCalculator.ScaleLikeReference(Result(1, 1), 4000, 3000, 10, 10));
    }

    [Theory]
    [InlineData(1, 0, 0, 300, 0)]      // clockwise: top-left goes to top-right
    [InlineData(1, 400, 300, 0, 400)]  // bottom-right goes to bottom-left
    [InlineData(-1, 0, 0, 0, 400)]     // counter-clockwise: top-left goes to bottom-left
    [InlineData(2, 100, 50, 300, 250)]
    public void Rotate_MapsPixelCornersLikeTheRaster(int turns, double x, double y, double ex, double ey)
    {
        // A 400x300 image.
        var p = ImagePixelTransforms.Rotate(turns, 400, 300).Transform(new PointD(x, y));
        Assert.Equal(ex, p.X, 9);
        Assert.Equal(ey, p.Y, 9);
    }

    [Fact]
    public void FlipCropResize_MapPoints()
    {
        Assert.Equal(new PointD(390, 20), ImagePixelTransforms.Flip(FlipAxis.Horizontal, 400, 300).Transform(new PointD(10, 20)));
        Assert.Equal(new PointD(10, 280), ImagePixelTransforms.Flip(FlipAxis.Vertical, 400, 300).Transform(new PointD(10, 20)));
        Assert.Equal(new PointD(5, 10), ImagePixelTransforms.Crop(new PixelRect(100, 50, 200, 100)).Transform(new PointD(105, 60)));
        Assert.Equal(new PointD(50, 25), ImagePixelTransforms.Resize(400, 300, 200, 150).Transform(new PointD(100, 50)));
    }
}
