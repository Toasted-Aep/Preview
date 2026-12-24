using System.Numerics;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Geometry;
using static PreviewClone.Core.Tests.TestSupport;

namespace PreviewClone.Core.Tests.Coordinates;

public sealed class ImageAndSceneMapperTests
{
    [Fact]
    public void Image_TopLeftOriginMapsToPlacementCorner()
    {
        var mapper = new ImageCoordinateMapper(400, 300, new RectD(50, 60, 200, 150), new ViewportTransform());

        Near(new PointD(50, 60), mapper.ToScreen(new PointD(0, 0)));
        Near(new PointD(250, 210), mapper.ToScreen(new PointD(400, 300)));
        Near(0.5, mapper.ScreenPixelsPerImagePixel);
        Assert.Equal(CoordinateSpaceKind.ImagePixels, mapper.Space);
    }

    [Fact]
    public void Image_PixelAt_FloorsAndRejectsOutside()
    {
        var mapper = new ImageCoordinateMapper(4, 4, new RectD(0, 0, 40, 40), new ViewportTransform());

        Assert.Equal((0, 0), mapper.PixelAt(new PointD(0, 0)));
        Assert.Equal((2, 3), mapper.PixelAt(new PointD(29.9, 39.9)));
        Assert.Null(mapper.PixelAt(new PointD(40, 10)));
        Assert.Null(mapper.PixelAt(new PointD(-0.1, 10)));
    }

    [Fact]
    public void Image_ToPixelRect_CoversAndClips()
    {
        var mapper = new ImageCoordinateMapper(10, 10, new RectD(0, 0, 100, 100), new ViewportTransform());

        Assert.Equal(new PixelRect(1, 1, 2, 2), mapper.ToPixelRect(new RectD(15, 15, 10, 10)));
        Assert.Equal(new PixelRect(8, 0, 2, 3), mapper.ToPixelRect(new RectD(85, -50, 100, 75)));
    }

    [Fact]
    public void Image_RoundTripsThroughZoomedRotatedViewport()
    {
        var viewport = new ViewportTransform { Zoom = 3.5, Pan = new PointD(12, -9), CanvasRotationDegrees = 270, RasterizationScale = 2 };
        var mapper = new ImageCoordinateMapper(640, 480, new RectD(16, 16, 640, 480), viewport);

        foreach (var p in new[] { new PointD(0, 0), new PointD(639.5, 479.5), new PointD(320.25, 17) })
        {
            Near(p, mapper.ToDocument(mapper.ToScreen(p)), 1e-9);
        }
    }

    [Fact]
    public void Image_RejectsInvalidDimensions()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ImageCoordinateMapper(0, 10, new RectD(0, 0, 1, 1), new ViewportTransform()));
        Assert.Throws<ArgumentException>(() => new ImageCoordinateMapper(10, 10, RectD.Empty, new ViewportTransform()));
    }

    private static SceneCoordinateMapper CreateScene(out Vector3 eye, out Vector3 target)
    {
        eye = new Vector3(0, 0, 10);
        target = Vector3.Zero;
        var view = Matrix4x4.CreateLookAt(eye, target, Vector3.UnitY);
        var projection = Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3, 1920f / 1080f, 0.1f, 100f);
        return new SceneCoordinateMapper(view, projection, new SizeD(1920, 1080));
    }

    [Fact]
    public void Scene_TargetProjectsToViewportCentre()
    {
        var mapper = CreateScene(out _, out var target);

        Assert.True(mapper.TryProject(target, out var screen, out var depth));
        Near(new PointD(960, 540), screen, 1e-3);
        Assert.InRange(depth, 0, 1);
        Assert.Equal(CoordinateSpaceKind.SceneWorldMeters, mapper.Space);
    }

    [Fact]
    public void Scene_RightHandedAxesProjectRightAndUp()
    {
        var mapper = CreateScene(out _, out _);

        var right = mapper.Project(new Vector3(1, 0, 0));
        var up = mapper.Project(new Vector3(0, 1, 0));
        Assert.True(right.X > 960);
        Assert.True(up.Y < 540, "Screen y grows downwards, so +Y in the world must move up on screen.");
    }

    [Fact]
    public void Scene_UnprojectCentreRay_PointsAtTarget()
    {
        var mapper = CreateScene(out var eye, out _);

        var ray = mapper.Unproject(new PointD(960, 540));
        Assert.True(Vector3.Distance(Vector3.Normalize(-eye), ray.Direction) < 1e-4f);
        Assert.True(Math.Abs(ray.Origin.Z - 9.9f) < 1e-3f, $"The ray starts on the near plane, got {ray.Origin}.");
    }

    [Fact]
    public void Scene_ProjectUnprojectRoundTrip()
    {
        var mapper = CreateScene(out _, out _);
        var world = new Vector3(1.5f, -0.75f, 2f);

        Assert.True(mapper.TryProject(world, out var screen, out var depth));
        var back = mapper.UnprojectPoint(screen, depth);
        Assert.True(Vector3.Distance(world, back) < 1e-3f, $"{world} vs {back}");
    }

    [Fact]
    public void Scene_PointBehindCameraIsReported()
    {
        var mapper = CreateScene(out _, out _);

        Assert.False(mapper.TryProject(new Vector3(0, 0, 20), out _, out _));
    }

    [Fact]
    public void Scene_RejectsEmptyViewportAndSingularMatrices()
    {
        Assert.Throws<ArgumentException>(() => new SceneCoordinateMapper(Matrix4x4.Identity, Matrix4x4.Identity, new SizeD(0, 10)));
        var singular = new Matrix4x4();
        Assert.Throws<ArgumentException>(() => new SceneCoordinateMapper(Matrix4x4.Identity, singular, new SizeD(10, 10)));
    }

    [Fact]
    public void Ray_PointAt()
    {
        var ray = new Ray3D(Vector3.Zero, Vector3.UnitX);
        Assert.Equal(new Vector3(2, 0, 0), ray.PointAt(2));
    }
}
