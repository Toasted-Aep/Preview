using System.Numerics;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.Scene3D;
using static PreviewClone.Core.Tests.M4.SceneModelTests;

namespace PreviewClone.Core.Tests.M4;

public sealed class CameraTests
{
    private static readonly SizeD Viewport = new(800, 600);

    [Fact]
    public void ReverseZ_MapsNearToOneAndFarToZero()
    {
        var projection = ReverseZProjection.Perspective(MathF.PI / 3, 1.5f, 0.1f, 100f);
        var infinite = ReverseZProjection.Perspective(MathF.PI / 3, 1.5f, 0.1f, float.PositiveInfinity);

        Assert.Equal(1f, Depth(projection, -0.1f), 5);
        Assert.Equal(0f, Depth(projection, -100f), 5);
        Assert.True(Depth(projection, -1f) > Depth(projection, -10f));
        Assert.Equal(1f, Depth(infinite, -0.1f), 5);
        Assert.InRange(Depth(infinite, -1e6f), 0f, 1e-6f);

        static float Depth(Matrix4x4 m, float z)
        {
            var clip = Vector4.Transform(new Vector4(0, 0, z, 1), m);
            return clip.Z / clip.W;
        }
    }

    [Fact]
    public void ReverseZ_OffCenterWindowMapsToNdcEdges()
    {
        var m = ReverseZProjection.PerspectiveOffCenter(-1, 3, -1, 1, 1, 10);

        var topRight = Vector4.Transform(new Vector4(3, 1, -1, 1), m);
        var bottomLeft = Vector4.Transform(new Vector4(-1, -1, -1, 1), m);

        Assert.Equal(1f, topRight.X / topRight.W, 5);
        Assert.Equal(1f, topRight.Y / topRight.W, 5);
        Assert.Equal(-1f, bottomLeft.X / bottomLeft.W, 5);
        Assert.Throws<ArgumentOutOfRangeException>(() => ReverseZProjection.PerspectiveOffCenter(-1, 1, -1, 1, 1, 1));
    }

    [Fact]
    public void CameraState_ProjectionRayAndMatricesAgree()
    {
        var camera = new CameraState(new Vector3(1, 2, 5), new Vector3(0, 0.5f, 0), Vector3.UnitY, MathF.PI / 4, 0.1f, 100f);
        var world = new Vector3(0.5f, 0.3f, -0.2f);

        Assert.True(camera.TryProject(world, Viewport, out var pixel, out var depth));
        var ray = camera.GetRay(pixel, Viewport);
        var toPoint = Vector3.Normalize(world - camera.Position);
        Assert.True(Vector3.Distance(toPoint, ray.Direction) < 1e-4f);

        var clip = Vector4.Transform(new Vector4(world, 1), camera.GetViewMatrix() * camera.GetProjectionMatrix((float)(Viewport.Width / Viewport.Height)));
        var ndcX = clip.X / clip.W;
        var ndcY = clip.Y / clip.W;
        Assert.Equal((ndcX + 1) * 0.5 * Viewport.Width, pixel.X, 2);
        Assert.Equal((1 - ndcY) * 0.5 * Viewport.Height, pixel.Y, 2);
        Assert.Equal(clip.W, depth, 3);
        Assert.False(camera.TryProject(camera.Position - camera.Forward, Viewport, out _, out _));
    }

    [Fact]
    public void CameraState_CameraToWorldInvertsTheViewMatrix()
    {
        var camera = new CameraState(new Vector3(3, -2, 7), new Vector3(1, 1, 1), Vector3.UnitZ, 0.8f, 0.5f, 50f);

        var product = camera.GetViewMatrix() * camera.GetCameraToWorld();

        Assert.True(IsNear(Matrix4x4.Identity, product), product.ToString());
    }

    [Fact]
    public void CameraState_RejectsDegenerateCameras()
    {
        Assert.Throws<ArgumentException>(() => new CameraState(Vector3.One, Vector3.One, Vector3.UnitY, 1f, 0.1f, 10f));
        Assert.Throws<ArgumentException>(() => new CameraState(Vector3.Zero, Vector3.UnitY, Vector3.UnitY, 1f, 0.1f, 10f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CameraState(Vector3.Zero, -Vector3.UnitZ, Vector3.UnitY, 1f, 1f, 1f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CameraState(Vector3.Zero, -Vector3.UnitZ, Vector3.UnitY, MathF.PI, 0.1f, 10f));
    }

    [Fact]
    public void CameraState_FromSceneCameraLooksDownMinusZOfThePrim()
    {
        var prim = new SceneCamera("/Cam") { FocusDistance = 4, ClippingNear = 0.5, ClippingFar = 200 };
        var world = Matrix4x4.CreateRotationY(MathF.PI / 2) * Matrix4x4.CreateTranslation(10, 0, 0);

        var camera = CameraState.FromSceneCamera(prim, world);

        AssertNear(new Vector3(10, 0, 0), camera.Position);
        AssertNear(new Vector3(6, 0, 0), camera.Target);
        AssertNear(Vector3.UnitY, camera.TrueUp);
        Assert.Equal((float)prim.VerticalFovRadians, camera.VerticalFovRadians, 6);
        Assert.Equal((0.5f, 200f), (camera.Near, camera.Far));
    }

    [Fact]
    public void Orbit_YawsAroundTheUpAxisAndKeepsTheDistance()
    {
        var controller = new OrbitCameraController(UpAxis.Y) { OrbitRadiansPerPixel = 0.01f };
        controller.Camera = new CameraState(new Vector3(0, 0, 5), Vector3.Zero, Vector3.UnitY, 0.8f, 0.1f, 100f);

        Assert.True(controller.Orbit(Math.PI / 2 / 0.01, 0));

        AssertNear(new Vector3(-5, 0, 0), controller.Camera.Position, 1e-3f);
        AssertNear(Vector3.Zero, controller.Camera.Target);
        Assert.Equal(5f, controller.Camera.Distance, 4);
    }

    [Fact]
    public void Orbit_ClampsPitchShortOfThePoles()
    {
        var controller = new OrbitCameraController(UpAxis.Y);
        controller.Camera = new CameraState(new Vector3(0, 0, 5), Vector3.Zero, Vector3.UnitY, 0.8f, 0.1f, 100f);

        controller.Orbit(0, 1e6);

        Assert.Equal(5f * MathF.Sin(89f * MathF.PI / 180f), controller.Camera.Position.Y, 3);
        Assert.Equal(5f, controller.Camera.Distance, 4);
    }

    [Fact]
    public void Orbit_ZUpRaisesTheEyeAlongZ()
    {
        var controller = new OrbitCameraController(UpAxis.Z);
        var start = controller.Camera;
        Assert.True(start.Position.Y < 0 && MathF.Abs(start.Position.Z) < 1e-5f);

        controller.Orbit(0, 100);

        Assert.True(controller.Camera.Position.Z > 1f);
        AssertNear(Vector3.UnitZ, controller.Camera.Up);
    }

    [Fact]
    public void Pan_MovesThePointUnderTheCursorWithTheCursor()
    {
        var controller = new OrbitCameraController();
        controller.Camera = new CameraState(new Vector3(2, 3, 6), new Vector3(0, 1, 0), Vector3.UnitY, 0.9f, 0.1f, 100f);
        var anchor = controller.Camera.Target;
        controller.Camera.TryProject(anchor, Viewport, out var before, out _);

        controller.Pan(40, -10, Viewport.Height);

        controller.Camera.TryProject(anchor, Viewport, out var after, out _);
        Assert.Equal(before.X + 40, after.X, 2);
        Assert.Equal(before.Y - 10, after.Y, 2);
    }

    [Fact]
    public void Zoom_DolliesTowardTheCursorKeepingItsPointFixed()
    {
        var controller = new OrbitCameraController();
        controller.Camera = new CameraState(new Vector3(0, 0, 10), Vector3.Zero, Vector3.UnitY, 0.9f, 0.1f, 100f);
        var cursor = new PointD(600, 200);
        var ray = controller.Camera.GetRay(cursor, Viewport);
        var anchor = ray.PointAt(10f / Vector3.Dot(ray.Direction, controller.Camera.Forward));

        controller.Zoom(0.5, cursor, Viewport);

        Assert.Equal(5f, controller.Camera.Distance, 4);
        controller.Camera.TryProject(anchor, Viewport, out var after, out _);
        Assert.Equal(cursor.X, after.X, 2);
        Assert.Equal(cursor.Y, after.Y, 2);
    }

    [Fact]
    public void Zoom_StopsAtAMinimumDistance()
    {
        var controller = new OrbitCameraController();
        controller.SetSceneBounds(new BoundingBox3D(new Vector3(-1), new Vector3(1)));

        controller.Zoom(1e-9, new PointD(400, 300), Viewport);

        Assert.True(controller.Camera.Distance >= 1e-4f, controller.Camera.Distance.ToString());
        Assert.True(controller.Camera.Near > 0 && controller.Camera.Far > controller.Camera.Near);
    }

    [Fact]
    public void FrameBounds_FitsTheBoundsAndKeepsTheViewDirection()
    {
        var controller = new OrbitCameraController();
        controller.Camera = new CameraState(new Vector3(5, 5, 5), new Vector3(4, 4, 4), Vector3.UnitY, 0.7f, 0.1f, 100f);
        var forward = controller.Camera.Forward;
        var bounds = new BoundingBox3D(new Vector3(9, -1, -1), new Vector3(11, 1, 1));

        Assert.True(controller.FrameBounds(bounds, 2.0));

        var camera = controller.Camera;
        AssertNear(forward, camera.Forward);
        AssertNear(bounds.Center, camera.Target);
        Assert.Equal(bounds.Radius / MathF.Sin(0.35f) * 1.1f, camera.Distance, 3);
        Assert.True(camera.Far >= camera.Distance + bounds.Radius && camera.Near > 0);
        foreach (var corner in Corners(bounds))
        {
            Assert.True(camera.TryProject(corner, new SizeD(1200, 600), out var p, out _));
            Assert.InRange(p.X, 0, 1200);
            Assert.InRange(p.Y, 0, 600);
        }
    }

    [Fact]
    public void LockedController_IgnoresNavigation()
    {
        var controller = new OrbitCameraController { IsLocked = true };
        var before = controller.Camera;

        Assert.False(controller.Orbit(50, 50));
        Assert.False(controller.Pan(10, 10, 600));
        Assert.False(controller.ZoomByWheel(120, new PointD(1, 1), Viewport));
        Assert.False(controller.FrameBounds(new BoundingBox3D(Vector3.Zero, Vector3.One), 1));
        Assert.Same(before, controller.Camera);
    }

    private static IEnumerable<Vector3> Corners(BoundingBox3D b)
    {
        for (var i = 0; i < 8; i++)
        {
            yield return new Vector3((i & 1) == 0 ? b.Min.X : b.Max.X, (i & 2) == 0 ? b.Min.Y : b.Max.Y, (i & 4) == 0 ? b.Min.Z : b.Max.Z);
        }
    }

    internal static bool IsNear(Matrix4x4 a, Matrix4x4 b, float tolerance = 1e-4f)
    {
        for (var r = 0; r < 4; r++)
        {
            for (var c = 0; c < 4; c++)
            {
                if (MathF.Abs(a[r, c] - b[r, c]) > tolerance)
                {
                    return false;
                }
            }
        }

        return true;
    }
}
