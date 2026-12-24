using PreviewClone.Core.Geometry;
using static PreviewClone.Core.Tests.TestSupport;

namespace PreviewClone.Core.Tests.Geometry;

public sealed class Matrix2DTests
{
    [Fact]
    public void Identity_LeavesPointsUnchanged()
    {
        Assert.True(Matrix2D.Identity.IsIdentity);
        Assert.Equal(new PointD(3, -7), Matrix2D.Identity.Transform(new PointD(3, -7)));
    }

    [Fact]
    public void Rotation90_IsExactAndClockwiseInYDownSpace()
    {
        var m = Matrix2D.CreateRotation(90);

        Assert.Equal(new PointD(0, 1), m.Transform(new PointD(1, 0)));
        Assert.Equal(new PointD(-1, 0), m.Transform(new PointD(0, 1)));
        Assert.Equal(0.0, m.M11);
        Assert.Equal(1.0, m.M12);
    }

    [Theory]
    [InlineData(-90, 270)]
    [InlineData(450, 90)]
    [InlineData(720, 0)]
    public void Rotation_NormalizesEquivalentAngles(double angle, double equivalent)
    {
        Assert.Equal(Matrix2D.CreateRotation(equivalent), Matrix2D.CreateRotation(angle));
    }

    [Fact]
    public void RotationAboutCenter_KeepsCenterFixed()
    {
        var center = new PointD(10, 5);
        var m = Matrix2D.CreateRotation(37, center);

        Near(center, m.Transform(center));
        Near(new PointD(10, 15), Matrix2D.CreateRotation(90, center).Transform(new PointD(20, 5)));
    }

    [Fact]
    public void Multiply_AppliesLeftOperandFirst()
    {
        var translateThenScale = Matrix2D.CreateTranslation(10, 0) * Matrix2D.CreateScale(2);
        var scaleThenTranslate = Matrix2D.CreateScale(2) * Matrix2D.CreateTranslation(10, 0);

        Assert.Equal(new PointD(22, 2), translateThenScale.Transform(new PointD(1, 1)));
        Assert.Equal(new PointD(12, 2), scaleThenTranslate.Transform(new PointD(1, 1)));
    }

    [Fact]
    public void ScaleAboutCenter_KeepsCenterFixed()
    {
        var m = Matrix2D.CreateScale(3, 2, new PointD(5, 5));

        Assert.Equal(new PointD(5, 5), m.Transform(new PointD(5, 5)));
        Assert.Equal(new PointD(8, 7), m.Transform(new PointD(6, 6)));
    }

    [Fact]
    public void Invert_RoundTripsComposite()
    {
        var m = Matrix2D.CreateRotation(33) * Matrix2D.CreateScale(2.5, 0.5) * Matrix2D.CreateTranslation(-7, 12);
        var inverse = m.Invert();
        var p = new PointD(3.25, -8.5);

        Near(p, inverse.Transform(m.Transform(p)), 1e-12);
        Assert.True((m * inverse).IsNear(Matrix2D.Identity, 1e-12));
    }

    [Fact]
    public void Singular_TryInvertFails_InvertThrows()
    {
        var singular = Matrix2D.CreateScale(0, 1);

        Assert.False(singular.IsInvertible);
        Assert.False(singular.TryInvert(out var inverse));
        Assert.Equal(Matrix2D.Identity, inverse);
        Assert.Throws<InvalidOperationException>(() => singular.Invert());
    }

    [Fact]
    public void TransformVector_IgnoresTranslation()
    {
        var m = Matrix2D.CreateScale(2) * Matrix2D.CreateTranslation(100, 100);

        Assert.Equal(new PointD(2, 4), m.TransformVector(new PointD(1, 2)));
    }

    [Fact]
    public void TransformBounds_ReturnsAxisAlignedBoxOfRotatedRect()
    {
        var m = Matrix2D.CreateRotation(90);

        Near(new RectD(-20, 0, 20, 10), m.TransformBounds(new RectD(0, 0, 10, 20)));
        Near(new RectD(-Math.Sqrt(0.5), 0, Math.Sqrt(2), Math.Sqrt(2)), Matrix2D.CreateRotation(45).TransformBounds(new RectD(0, 0, 1, 1)), 1e-12);
    }

    [Fact]
    public void Equality_IsExactCoefficientComparison()
    {
        Assert.Equal(Matrix2D.CreateTranslation(1, 2), new Matrix2D(1, 0, 0, 1, 1, 2));
        Assert.NotEqual(Matrix2D.CreateTranslation(1, 2), Matrix2D.CreateTranslation(1, 2.000001));
        Assert.True(Matrix2D.CreateTranslation(1, 2) == new Matrix2D(1, 0, 0, 1, 1, 2));
    }
}
