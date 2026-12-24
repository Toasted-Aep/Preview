using PreviewClone.Core.Geometry;
using static PreviewClone.Core.Tests.TestSupport;

namespace PreviewClone.Core.Tests.Geometry;

public sealed class RotationAndOrientationTests
{
    [Theory]
    [InlineData(PageRotation.None, 1, PageRotation.Rotate90)]
    [InlineData(PageRotation.Rotate270, 1, PageRotation.None)]
    [InlineData(PageRotation.None, -1, PageRotation.Rotate270)]
    [InlineData(PageRotation.Rotate90, 6, PageRotation.Rotate270)]
    [InlineData(PageRotation.Rotate180, -7, PageRotation.Rotate270)]
    [InlineData(PageRotation.Rotate90, int.MinValue, PageRotation.Rotate90)]
    public void PageRotation_Add(PageRotation start, int quarterTurns, PageRotation expected)
    {
        Assert.Equal(expected, start.Add(quarterTurns));
    }

    [Theory]
    [InlineData(0, PageRotation.None)]
    [InlineData(-90, PageRotation.Rotate270)]
    [InlineData(450, PageRotation.Rotate90)]
    [InlineData(-540, PageRotation.Rotate180)]
    [InlineData(1080, PageRotation.None)]
    public void PageRotation_FromDegrees_NormalizesMultiplesOf90(int degrees, PageRotation expected)
    {
        Assert.Equal(expected, PageRotationExtensions.FromDegrees(degrees));
    }

    [Fact]
    public void PageRotation_FromDegrees_RejectsNonMultiples()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => PageRotationExtensions.FromDegrees(45));
        Assert.False(PageRotationExtensions.TryFromDegrees(100, out _));
        Assert.True(PageRotationExtensions.TryFromDegrees(-270, out var r));
        Assert.Equal(PageRotation.Rotate90, r);
    }

    [Fact]
    public void PageRotation_SwapsDimensionsAndQuarterTurns()
    {
        Assert.True(PageRotation.Rotate90.SwapsDimensions());
        Assert.True(PageRotation.Rotate270.SwapsDimensions());
        Assert.False(PageRotation.Rotate180.SwapsDimensions());
        Assert.Equal(3, PageRotation.Rotate270.ToQuarterTurns());
        Assert.Equal(180, PageRotation.Rotate180.ToDegrees());
    }

    [Theory]
    [InlineData(0, ExifOrientation.Normal)]
    [InlineData(9, ExifOrientation.Normal)]
    [InlineData(-3, ExifOrientation.Normal)]
    [InlineData(6, ExifOrientation.Rotate90Clockwise)]
    public void Exif_FromTagValue_MapsOutOfRangeToNormal(int raw, ExifOrientation expected)
    {
        Assert.Equal(expected, ExifOrientationExtensions.FromTagValue(raw));
    }

    public static TheoryData<ExifOrientation> AllOrientations()
        => new(Enum.GetValues<ExifOrientation>());

    [Theory]
    [MemberData(nameof(AllOrientations))]
    public void Exif_NormalizingTransform_AgreesWithPixelMapping(ExifOrientation orientation)
    {
        const int w = 4;
        const int h = 3;
        var m = orientation.GetNormalizingTransform(w, h);
        var (nw, nh) = orientation.GetNormalizedSize(w, h);
        var seen = new HashSet<(int, int)>();
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var mapped = orientation.MapStoredPixel(x, y, w, h);
                var centre = m.Transform(new PointD(x + 0.5, y + 0.5));
                Near(new PointD(mapped.X + 0.5, mapped.Y + 0.5), centre);
                Assert.InRange(mapped.X, 0, nw - 1);
                Assert.InRange(mapped.Y, 0, nh - 1);
                Assert.True(seen.Add(mapped), "The pixel mapping must be a bijection.");
            }
        }
    }

    [Theory]
    [MemberData(nameof(AllOrientations))]
    public void Exif_FlipThenRotate_ComposesToNormalizingTransform(ExifOrientation orientation)
    {
        const double w = 5;
        const double h = 2;
        var (flip, turns) = orientation.ToFlipThenRotate();
        var m = flip ? new Matrix2D(-1, 0, 0, 1, w, 0) : Matrix2D.Identity;
        var cw = w;
        var ch = h;
        for (var i = 0; i < turns; i++)
        {
            // Rotate the current (cw × ch) image 90° clockwise: (u, v) → (ch - v, u).
            m *= new Matrix2D(0, 1, -1, 0, ch, 0);
            (cw, ch) = (ch, cw);
        }

        Assert.True(m.IsNear(orientation.GetNormalizingTransform(w, h)), $"{orientation}: {m} vs {orientation.GetNormalizingTransform(w, h)}");
    }

    [Fact]
    public void Exif_Rotate90Clockwise_MovesTopLeftToTopRight()
    {
        // Stored 4×3; displayed 3×4. The stored top-left pixel ends up in the top-right corner.
        Assert.Equal((2, 0), ExifOrientation.Rotate90Clockwise.MapStoredPixel(0, 0, 4, 3));
        Assert.Equal((0, 3), ExifOrientation.Rotate270Clockwise.MapStoredPixel(0, 0, 4, 3));
        Assert.Equal((3, 0), ExifOrientation.FlipHorizontal.MapStoredPixel(0, 0, 4, 3));
        Assert.Equal((0, 0), ExifOrientation.Transpose.MapStoredPixel(0, 0, 4, 3));
    }

    [Fact]
    public void Exif_SwapsDimensionsOnlyForTags5To8()
    {
        Assert.Equal(
            new[] { ExifOrientation.Transpose, ExifOrientation.Rotate90Clockwise, ExifOrientation.Transverse, ExifOrientation.Rotate270Clockwise },
            Enum.GetValues<ExifOrientation>().Where(o => o.SwapsDimensions()));
        Assert.Equal((3, 4), ExifOrientation.Rotate90Clockwise.GetNormalizedSize(4, 3));
        Assert.False(ExifOrientation.Normal.RequiresTransform());
        Assert.True(ExifOrientation.FlipVertical.RequiresTransform());
    }
}
