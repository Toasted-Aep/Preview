using System.Numerics;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.Scene3D;

namespace PreviewClone.Core.Tests.M4;

public sealed class GizmoMathTests
{
    private static readonly SizeD Viewport = new(800, 600);
    private static readonly PointD Center = new(400, 300);
    private static readonly CameraState Camera = new(new Vector3(0, 0, 10), Vector3.Zero, Vector3.UnitY, MathF.PI / 3, 0.1f, 100f);

    private static float UnitsPerPixel => Camera.WorldUnitsPerPixel(10f, Viewport.Height);

    [Fact]
    public void ScreenConstantScale_GrowsLinearlyWithDepth()
    {
        var near = GizmoMath.ScreenConstantScale(Camera, new Vector3(0, 0, 5), Viewport.Height, 100);
        var far = GizmoMath.ScreenConstantScale(Camera, Vector3.Zero, Viewport.Height, 100);

        Assert.Equal(2f, far / near, 4);
        Assert.Equal(100 * UnitsPerPixel, far, 5);
    }

    [Fact]
    public void AxisDrag_FollowsTheCursorAlongTheAxis()
    {
        var start = Camera.GetRay(Center, Viewport);
        var current = Camera.GetRay(new PointD(460, 320), Viewport);

        Assert.True(GizmoMath.TryAxisDrag(start, current, Vector3.Zero, Vector3.UnitX, out var deltaX));
        Assert.True(GizmoMath.TryAxisDrag(start, current, Vector3.Zero, Vector3.UnitY, out var deltaY));

        // The ray through the cursor meets the z = 0 plane at (x0, y0); its closest approach to the X axis (camera 10 units
        // away on +Z) is at x0 · 100 / (100 + y0²), and to the Y axis at y0 · 100 / (100 + x0²).
        float x0 = 60 * UnitsPerPixel, y0 = -20 * UnitsPerPixel;
        Assert.Equal(x0 * 100f / (100f + (y0 * y0)), deltaX, 4);
        Assert.Equal(y0 * 100f / (100f + (x0 * x0)), deltaY, 4);
    }

    [Fact]
    public void AxisDrag_IsRejectedWhenTheAxisFacesTheView()
    {
        var start = Camera.GetRay(Center, Viewport);
        var current = Camera.GetRay(new PointD(500, 300), Viewport);

        Assert.False(GizmoMath.TryAxisDrag(start, current, Vector3.Zero, Vector3.UnitZ, out var delta));
        Assert.Equal(0f, delta);
    }

    [Fact]
    public void ScreenPlaneDrag_MovesInTheViewPlane()
    {
        var start = Camera.GetRay(Center, Viewport);
        var current = Camera.GetRay(new PointD(430, 260), Viewport);

        Assert.True(GizmoMath.TryScreenPlaneDrag(start, current, Vector3.Zero, Camera.Forward, out var delta));

        SceneModelTests.AssertNear(new Vector3(30, 40, 0) * UnitsPerPixel, delta);
    }

    [Fact]
    public void RingDrag_QuarterTurnAboutTheAxisFacingTheViewerIsCounterClockwise()
    {
        var degrees = GizmoMath.RingDragDegrees(Camera, Viewport, Vector3.Zero, Vector3.UnitZ, new PointD(500, 300), new PointD(400, 200), 80);

        Assert.Equal(90f, degrees, 2);
        Assert.Equal(-90f, GizmoMath.RingDragDegrees(Camera, Viewport, Vector3.Zero, -Vector3.UnitZ, new PointD(500, 300), new PointD(400, 200), 80), 2);
    }

    [Fact]
    public void RingDrag_EdgeOnRingUsesTheScreenTangent()
    {
        var degrees = GizmoMath.RingDragDegrees(Camera, Viewport, Vector3.Zero, Vector3.UnitX, new PointD(400, 300), new PointD(400, 350), 80);

        Assert.Equal(50f / 80f * 180f / MathF.PI, degrees, 2);
    }

    [Fact]
    public void Angles_WrapAndUnwrapContinuously()
    {
        Assert.Equal(-170f, GizmoMath.WrapDegrees(190f), 4);
        Assert.Equal(180f, GizmoMath.WrapDegrees(-180f), 4);
        Assert.Equal(190f, GizmoMath.UnwrapDegrees(170f, -170f), 4);
        Assert.Equal(-200f, GizmoMath.UnwrapDegrees(-170f, 160f), 4);
    }

    [Fact]
    public void Snapping_RoundsToIncrementsAndSuggestsNiceSteps()
    {
        Assert.Equal(30f, GizmoMath.Snap(37f, 15f));
        Assert.Equal(45f, GizmoMath.Snap(38f, 15f));
        Assert.Equal(1.234f, GizmoMath.Snap(1.234f, 0f));
        Assert.Equal(new Vector3(0.5f, -1f, 0f), GizmoMath.Snap(new Vector3(0.6f, -0.9f, 0.1f), 0.5f));
        Assert.Equal(0.1f, GizmoMath.SuggestTranslateIncrement(1f), 6);
        Assert.Equal(0.2f, GizmoMath.SuggestTranslateIncrement(3f), 6);
        Assert.Equal(0.5f, GizmoMath.SuggestTranslateIncrement(7f), 6);
        Assert.Equal(0.005f, GizmoMath.SuggestTranslateIncrement(0.05f), 7);
    }

    [Fact]
    public void ScaleDrags_AxisRatioUniformExponentialAndConstrainedProportions()
    {
        Assert.Equal(1.5f, GizmoMath.AxisScaleFactor(2f, 3f), 6);
        Assert.Equal(1f, GizmoMath.AxisScaleFactor(0f, 3f));
        Assert.Equal(1e-3f, GizmoMath.AxisScaleFactor(2f, -1f));
        Assert.Equal(2f, GizmoMath.UniformScaleFactor(new PointD(0, 0), new PointD(100, 0)), 5);
        Assert.Equal(2f, GizmoMath.UniformScaleFactor(new PointD(0, 0), new PointD(0, -100)), 5);
        Assert.Equal(0.5f, GizmoMath.UniformScaleFactor(new PointD(0, 0), new PointD(-100, 0)), 5);
        Assert.Equal(new Vector3(1, 2, 1), GizmoMath.ApplyScale(Vector3.One, 1, 2f, constrainProportions: false));
        Assert.Equal(new Vector3(2, 2, 2), GizmoMath.ApplyScale(Vector3.One, 1, 2f, constrainProportions: true));
        Assert.Equal(new Vector3(3, 3, 3), GizmoMath.ApplyScale(Vector3.One, null, 3f, constrainProportions: false));
    }

    [Fact]
    public void HitTest_MoveGizmoFindsTheGraySquareAndAxes()
    {
        Assert.Equal(GizmoHandleKind.ScreenPlane, Hit(TransformGizmoMode.Translate, Center));
        Assert.Equal(GizmoHandleKind.AxisX, Hit(TransformGizmoMode.Translate, new PointD(460, 303)));
        Assert.Equal(GizmoHandleKind.AxisY, Hit(TransformGizmoMode.Translate, new PointD(402, 230)));
        Assert.Equal(GizmoHandleKind.None, Hit(TransformGizmoMode.Translate, new PointD(300, 400)));
        Assert.Equal(GizmoHandleKind.None, Hit(TransformGizmoMode.None, Center));
    }

    [Fact]
    public void HitTest_RotateGizmoFindsRingsAndTheGrayViewRing()
    {
        Assert.Equal(GizmoHandleKind.RingZ, Hit(TransformGizmoMode.Rotate, new PointD(457, 243)));
        Assert.Equal(GizmoHandleKind.RingX, Hit(TransformGizmoMode.Rotate, new PointD(402, 260)));
        Assert.Equal(GizmoHandleKind.ViewRing, Hit(TransformGizmoMode.Rotate, new PointD(496, 300)));
    }

    [Fact]
    public void HitTest_ScaleGizmoFindsTheCentreAndAxisCubes()
    {
        Assert.Equal(GizmoHandleKind.ScaleUniform, Hit(TransformGizmoMode.Scale, new PointD(403, 303)));
        Assert.Equal(GizmoHandleKind.ScaleY, Hit(TransformGizmoMode.Scale, new PointD(409, 204)));
        Assert.Equal(GizmoMath.AxisIndex(GizmoHandleKind.ScaleY), GizmoMath.AxisIndex(GizmoHandleKind.RingY));
        Assert.Null(GizmoMath.AxisIndex(GizmoHandleKind.ScaleUniform));
    }

    private static GizmoHandleKind Hit(TransformGizmoMode mode, PointD cursor)
        => GizmoMath.HitTest(mode, Camera, Viewport, Vector3.Zero, Matrix4x4.Identity, cursor);
}
