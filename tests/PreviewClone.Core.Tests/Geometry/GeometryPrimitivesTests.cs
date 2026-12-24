using PreviewClone.Core.Geometry;
using static PreviewClone.Core.Tests.TestSupport;

namespace PreviewClone.Core.Tests.Geometry;

public sealed class GeometryPrimitivesTests
{
    [Fact]
    public void PointD_ArithmeticAndDistance()
    {
        var a = new PointD(3, 4);
        var b = new PointD(1, 1);

        Assert.Equal(new PointD(4, 5), a + b);
        Assert.Equal(new PointD(2, 3), a - b);
        Assert.Equal(new PointD(6, 8), a * 2);
        Assert.Equal(new PointD(-3, -4), -a);
        Assert.Equal(5.0, a.Length);
        Assert.Equal(Math.Sqrt(13), a.DistanceTo(b), 12);
    }

    [Fact]
    public void SizeD_EmptySwapAndAspect()
    {
        Assert.True(new SizeD(0, 10).IsEmpty);
        Assert.True(new SizeD(10, -1).IsEmpty);
        Assert.False(new SizeD(1, 1).IsEmpty);
        Assert.Equal(new SizeD(20, 10), new SizeD(10, 20).Swap());
        Assert.Equal(0.5, new SizeD(10, 20).AspectRatio);
        Assert.Equal(0, new SizeD(10, 0).AspectRatio);
    }

    [Fact]
    public void RectD_EdgesAndCenter()
    {
        var r = new RectD(10, 20, 30, 40);

        Assert.Equal(10, r.Left);
        Assert.Equal(20, r.Top);
        Assert.Equal(40, r.Right);
        Assert.Equal(60, r.Bottom);
        Assert.Equal(new PointD(25, 40), r.Center);
        Assert.False(r.IsEmpty);
    }

    [Fact]
    public void RectD_FromLTRB_NormalizesSwappedEdges()
    {
        Assert.Equal(new RectD(10, 20, 30, 40), RectD.FromLTRB(40, 60, 10, 20));
    }

    [Fact]
    public void RectD_Normalize_FlipsNegativeExtents()
    {
        Assert.Equal(new RectD(5, 5, 10, 20), new RectD(15, 25, -10, -20).Normalize());
    }

    [Theory]
    [InlineData(10, 20, true)]
    [InlineData(40, 60, true)]
    [InlineData(25, 40, true)]
    [InlineData(9.999, 30, false)]
    [InlineData(25, 60.001, false)]
    public void RectD_Contains_IncludesEdges(double x, double y, bool expected)
    {
        Assert.Equal(expected, new RectD(10, 20, 30, 40).Contains(new PointD(x, y)));
    }

    [Fact]
    public void RectD_IntersectsWith_ExcludesTouchingEdges()
    {
        var a = new RectD(0, 0, 10, 10);

        Assert.True(a.IntersectsWith(new RectD(5, 5, 10, 10)));
        Assert.False(a.IntersectsWith(new RectD(10, 0, 5, 5)));
        Assert.False(a.IntersectsWith(new RectD(20, 20, 5, 5)));
    }

    [Fact]
    public void RectD_Intersect_ReturnsOverlapOrEmpty()
    {
        var a = new RectD(0, 0, 10, 10);

        Assert.Equal(new RectD(5, 5, 5, 5), a.Intersect(new RectD(5, 5, 10, 10)));
        Assert.True(a.Intersect(new RectD(20, 20, 5, 5)).IsEmpty);
    }

    [Fact]
    public void RectD_Union_TreatsEmptyAsIdentity()
    {
        var a = new RectD(0, 0, 10, 10);
        var b = new RectD(20, -5, 5, 5);

        Assert.Equal(new RectD(0, -5, 25, 15), a.Union(b));
        Assert.Equal(a, RectD.Empty.Union(a));
        Assert.Equal(a, a.Union(RectD.Empty));
        Assert.Equal(new RectD(0, 0, 15, 12), a.Union(new PointD(15, 12)));
    }

    [Fact]
    public void RectD_Inflate_GrowsAndNeverGoesNegative()
    {
        var r = new RectD(10, 10, 20, 20);

        Assert.Equal(new RectD(5, 8, 30, 24), r.Inflate(5, 2));
        var shrunk = r.Inflate(-50);
        Assert.Equal(0, shrunk.Width);
        Assert.Equal(0, shrunk.Height);
        Assert.Equal(r.Center, shrunk.Center);
    }

    [Fact]
    public void RectD_BoundingBox_OfPoints()
    {
        Assert.Equal(new RectD(-1, 2, 6, 8), RectD.BoundingBox([new PointD(5, 2), new PointD(-1, 10), new PointD(0, 4)]));
        Assert.Equal(RectD.Empty, RectD.BoundingBox([]));
    }

    [Fact]
    public void PixelRect_IntersectContainsAndArea()
    {
        var r = new PixelRect(0, 0, 10, 10);

        Assert.Equal(new PixelRect(5, 5, 5, 5), r.Intersect(new PixelRect(5, 5, 10, 10)));
        Assert.True(r.Intersect(new PixelRect(10, 10, 5, 5)).IsEmpty);
        Assert.True(r.Contains(9, 9));
        Assert.False(r.Contains(10, 9));
        Assert.Equal(100, r.Area);
    }

    [Fact]
    public void PixelRect_FromRectOutward_CoversFractionalAndKeepsExact()
    {
        Assert.Equal(new PixelRect(1, 2, 3, 3), PixelRect.FromRectOutward(new RectD(1.2, 2.7, 2.5, 2.1)));
        Assert.Equal(new PixelRect(4, 5, 6, 7), PixelRect.FromRectOutward(new RectD(4 + 1e-9, 5, 6, 7 - 1e-9)));
        Assert.Equal(new PixelRect(1, 3, 3, 2), PixelRect.FromRectRounded(new RectD(1.2, 2.7, 2.5, 2.1)));
    }

    [Fact]
    public void RectD_Offset_And_Near()
    {
        Near(new RectD(11, 18, 3, 4), new RectD(10, 20, 3, 4).Offset(1, -2));
    }
}
