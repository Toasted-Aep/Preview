using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Geometry;
using PreviewClone.Overlay.Geometry;
using PreviewClone.Overlay.Handles;

namespace PreviewClone.Overlay.Tests.Geometry;

/// <summary>Which part of the overlay lies under the glass toolbar (<see cref="OverlayGlassGeometry.GetToolbarStripHeight"/>).</summary>
public sealed class ToolbarStripTests
{
    private static GlassCapsule Capsule(int id, double y, double height, GlassCapsuleKind kind = GlassCapsuleKind.Toolbar)
        => new(id, new RectD(100, y, 80, height), height / 2, kind);

    private static GlassScene Scene(double band, params GlassCapsule[] capsules) => new(capsules, 0.5f, 100, band, false, true);

    private const double Reach = OverlayGlassGeometry.ToolbarStripBlurReachDips;
    private const double Fade = GlassScene.ToolbarBandFadeDips;

    [Fact]
    public void CoversTheBandItsFadeAndTheBlurReach()
        => Assert.Equal(52 + Fade + Reach, OverlayGlassGeometry.GetToolbarStripHeight(Scene(52, Capsule(1, 10, 32))));

    [Fact]
    public void IncludesTheMarkupPillBelowTheToolbar_ButNoLoupesOrCapsulesFurtherDown()
    {
        var scene = Scene(
            52,
            Capsule(1, 600, 32), // a control at the bottom of the window
            Capsule(2, 58, 32, GlassCapsuleKind.MarkupPill),
            Capsule(3, 80, 200, GlassCapsuleKind.Loupe),
            Capsule(4, 60, 300, GlassCapsuleKind.Popover));

        Assert.Equal(90 + Reach, OverlayGlassGeometry.GetToolbarStripHeight(scene));
    }

    [Fact]
    public void DisabledGlassOrNoToolbar_HasNoStrip()
    {
        Assert.Equal(0, OverlayGlassGeometry.GetToolbarStripHeight(Scene(52) with { Enabled = false }));
        Assert.Equal(0, OverlayGlassGeometry.GetToolbarStripHeight(GlassScene.Disabled));
        Assert.Equal(0, OverlayGlassGeometry.GetToolbarStripHeight(Scene(0, Capsule(1, 600, 32))));
    }

    [Fact]
    public void PrimitiveBounds_ContainStrokeShadowAndHandles()
    {
        var path = new OverlayPathBuilder();
        path.AddRectangle(new RectD(10, 100, 50, 20));
        var shape = new PathPrimitive(path.Build()) { Stroke = new OverlayStroke(ColorRgba.Black, 6, []) };
        var bounds = OverlayPrimitiveBounds.Get(shape);
        Assert.True(bounds.X <= 7 && bounds.Y <= 97 && bounds.Right >= 63 && bounds.Bottom >= 123, bounds.ToString());
        Assert.InRange(bounds.Y, 90, 97);
        Assert.True(OverlayPrimitiveBounds.Get(shape with { HasShadow = true }, 1, 2).Bottom >= 128);

        var handle = new HandleGlyph(new PointD(40, 50), HandleKind.Bounds, HandleRole.TopLeft, 0, ColorRgba.White, ColorRgba.Black, 10, HandleGlyphShape.Circle);
        Assert.True(OverlayPrimitiveBounds.Get(handle, 2).Y <= 40);

        var text = new TextPrimitive([new TextRun("a", "Segoe UI", 12, ColorRgba.Black)], new SizeD(30, 10), new Matrix2D(2, 0, 0, 2, 100, 200));
        var box = OverlayPrimitiveBounds.Get(text);
        Assert.True(box.X <= 100 && box.Right >= 160 && box.Y <= 200 && box.Bottom >= 220);
        Assert.True(OverlayPrimitiveBounds.Get(new PathPrimitive(OverlayPath.Empty)).IsEmpty);
        Assert.True(OverlayPrimitiveBounds.Get(new MagnifierPrimitive(new PointD(50, 50), 20, 2)).Contains(new PointD(31, 50)));
    }
}
