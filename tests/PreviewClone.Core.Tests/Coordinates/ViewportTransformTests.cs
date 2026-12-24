using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Geometry;
using static PreviewClone.Core.Tests.TestSupport;

namespace PreviewClone.Core.Tests.Coordinates;

public sealed class ViewportTransformTests
{
    [Fact]
    public void Defaults_AreIdentity()
    {
        var v = new ViewportTransform();

        Assert.Equal(1.0, v.Zoom);
        Assert.True(v.ViewToScreen.IsIdentity);
    }

    [Theory]
    [InlineData(0.001, ViewportTransform.MinZoom)]
    [InlineData(1000, ViewportTransform.MaxZoom)]
    [InlineData(2.5, 2.5)]
    public void Zoom_IsClamped(double requested, double expected)
    {
        Assert.Equal(expected, new ViewportTransform { Zoom = requested }.Zoom);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    [InlineData(double.NaN)]
    public void Zoom_RejectsNonPositive(double value)
    {
        var v = new ViewportTransform();
        Assert.Throws<ArgumentOutOfRangeException>(() => v.Zoom = value);
    }

    [Fact]
    public void RasterizationScale_RejectsNonPositive()
    {
        var v = new ViewportTransform();
        Assert.Throws<ArgumentOutOfRangeException>(() => v.RasterizationScale = 0);
    }

    [Fact]
    public void CanvasRotation_IsNormalized()
    {
        Assert.Equal(270, new ViewportTransform { CanvasRotationDegrees = -90 }.CanvasRotationDegrees);
        Assert.Equal(30, new ViewportTransform { CanvasRotationDegrees = 390 }.CanvasRotationDegrees);
    }

    [Fact]
    public void ViewToScreen_RotatesThenZoomsThenPansThenScales()
    {
        var v = new ViewportTransform
        {
            CanvasRotationDegrees = 90,
            RotationCenter = new PointD(0, 0),
            Zoom = 2,
            Pan = new PointD(100, 50),
            RasterizationScale = 2,
        };

        // (10, 0) → rotate (0, 10) → zoom (0, 20) → pan (100, 70) → scale (200, 140).
        Near(new PointD(200, 140), v.ToScreen(new PointD(10, 0)));
        Near(new PointD(10, 0), v.ToView(new PointD(200, 140)));
        Assert.Equal(4.0, v.ScreenPixelsPerViewDip);
    }

    [Fact]
    public void ZoomAbout_KeepsAnchorStationary()
    {
        var v = new ViewportTransform { Zoom = 1.3, Pan = new PointD(15, -40), RasterizationScale = 1.5, CanvasRotationDegrees = 20, RotationCenter = new PointD(100, 100) };
        var anchor = new PointD(321, 210);
        var before = v.ToView(anchor);

        v.ZoomAbout(4.2, anchor);

        Assert.Equal(4.2, v.Zoom, 12);
        Near(anchor, v.ToScreen(before), 1e-9);
    }

    [Fact]
    public void ZoomAbout_RaisesChangedOnce()
    {
        var v = new ViewportTransform();
        var changed = 0;
        v.Changed += (_, _) => changed++;

        v.ZoomAbout(2, new PointD(50, 50));

        Assert.Equal(1, changed);
    }

    [Fact]
    public void Setters_RaiseChangedPerChange()
    {
        var v = new ViewportTransform();
        var changed = 0;
        v.Changed += (_, _) => changed++;

        v.Zoom = 2;
        v.Zoom = 2;
        v.PanBy(1, 1);

        Assert.Equal(2, changed);
    }

    [Fact]
    public void ComputeFitZoom_FitsLimitingDimension()
    {
        Assert.Equal(0.5, ViewportTransform.ComputeFitZoom(new SizeD(2000, 1000), new SizeD(1000, 1000)), 12);
        Assert.Equal(0.9, ViewportTransform.ComputeFitZoom(new SizeD(1000, 500), new SizeD(1000, 1000), 50), 12);
        Assert.Equal(1.0, ViewportTransform.ComputeFitZoom(SizeD.Empty, new SizeD(1000, 1000)));
    }

    [Fact]
    public void ResetCloneAndCopy()
    {
        var v = new ViewportTransform { Zoom = 3, Pan = new PointD(4, 5), CanvasRotationDegrees = 45, RasterizationScale = 2 };
        var clone = v.Clone();

        Assert.Equal(v.ViewToScreen, clone.ViewToScreen);
        v.Reset();
        Assert.Equal(1.0, v.Zoom);
        Assert.Equal(PointD.Zero, v.Pan);
        Assert.Equal(0, v.CanvasRotationDegrees);
        Assert.Equal(2.0, v.RasterizationScale);
        Assert.Equal(3.0, clone.Zoom);
    }
}
