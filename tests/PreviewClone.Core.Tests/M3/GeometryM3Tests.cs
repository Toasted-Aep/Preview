using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Tests.M3;

public sealed class GeometryM3Tests
{
    [Fact]
    public void QuadD_ContainsAndDistance_WorkForRotatedQuads()
    {
        var rotation = Matrix2D.CreateRotation(30);
        var quad = QuadD.FromRect(new RectD(0, 0, 10, 4)).Transform(rotation);

        Assert.True(quad.Contains(rotation.Transform(new PointD(5, 2))));
        Assert.False(quad.Contains(rotation.Transform(new PointD(5, 5))));
        TestSupport.Near(1, quad.DistanceTo(rotation.Transform(new PointD(5, 5))), 1e-9);
        TestSupport.Near(30, quad.AngleDegrees, 1e-9);
        TestSupport.Near(4, quad.Height, 1e-9);
    }

    [Fact]
    public void QuadD_Slice_ReturnsTheFractionalSubQuad()
    {
        var slice = QuadD.FromRect(new RectD(0, 0, 100, 10)).Slice(0.25, 0.5);

        TestSupport.Near(new RectD(25, 0, 25, 10), slice.Bounds);
    }

    [Fact]
    public void CubicBezier_LineAndFlatten_StayOnTheCurve()
    {
        var line = CubicBezier.Line(new PointD(0, 0), new PointD(9, 3));
        TestSupport.Near(new PointD(4.5, 1.5), line.Evaluate(0.5));

        var curve = new CubicBezier(new PointD(0, 0), new PointD(0, 50), new PointD(100, 50), new PointD(100, 0));
        var points = new List<PointD>();
        curve.Flatten(points, 0.1);

        Assert.Equal(curve.P3, points[^1]);
        Assert.InRange(points.Count, 8, 200);
        for (var i = 1; i < points.Count; i++)
        {
            var mid = new PointD((points[i - 1].X + points[i].X) / 2, (points[i - 1].Y + points[i].Y) / 2);
            Assert.True(MinDistanceToCurve(curve, mid) <= 0.1 + 1e-6);
        }
    }

    [Fact]
    public void BezierContour_RejectsOpenPathsAndReportsOrientation()
    {
        Assert.Throws<ArgumentException>(() => new BezierContour([CubicBezier.Line(new PointD(0, 0), new PointD(1, 0))]));

        var square = BezierContour.FromPolygon([new PointD(0, 0), new PointD(10, 0), new PointD(10, 10), new PointD(0, 10)]);
        TestSupport.Near(100, square.SignedArea(), 1e-9);
        TestSupport.Near(-100, square.Reverse().SignedArea(), 1e-9);
        TestSupport.Near(new RectD(5, 5, 10, 10), square.Transform(Matrix2D.CreateTranslation(5, 5)).ControlBounds);
    }

    private static double MinDistanceToCurve(CubicBezier curve, PointD p)
    {
        var best = double.PositiveInfinity;
        for (var i = 0; i <= 4000; i++)
        {
            best = Math.Min(best, curve.Evaluate(i / 4000.0).DistanceTo(p));
        }

        return best;
    }
}
