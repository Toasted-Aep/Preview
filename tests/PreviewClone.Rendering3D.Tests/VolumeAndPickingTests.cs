using System.Numerics;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.Scene3D;

namespace PreviewClone.Rendering3D.Tests;

/// <summary>Volume ray-marching against Beer–Lambert, and ID-buffer picking (M4-DESIGN §5 tests).</summary>
[Collection(WarpCollection.Name)]
public sealed class VolumeAndPickingTests(WarpFixture fixture)
{
    private static readonly CameraState Front = TestScenes.Camera(new Vector3(0, 0, 4), Vector3.Zero);
    private static readonly SizeD Viewport = new(64, 64);

    [Theory]
    [InlineData(0.5f)]
    [InlineData(2f)]
    public void ConstantDensityCube_TransmitsTheBeerLambertFraction(float densityScale)
    {
        using var renderer = new D3D12Scene3DRenderer(fixture.RequireProvider());
        renderer.SetScene(TestScenes.Snapshot(volumes: [Cube(densityScale, Vector3.Zero)]));

        var image = TestScenes.RenderLinear(renderer, Front, 64, 64, EnvironmentPreset.StageLights, transparent: true);

        // A 2-unit path through σ = densityScale per unit: alpha = 1 − exp(−2σ); no albedo, no emission, so no colour.
        var centre = TestScenes.Mean(image, 31, 31, 2, 2);
        Assert.Equal(1f - MathF.Exp(-2f * densityScale), centre.W, 0.01f);
        Assert.Equal(0f, centre.X, 0.002f);
        Assert.Equal(0f, TestScenes.Pixel(image, 2, 2).W);
    }

    [Fact]
    public void EmissiveVolume_AccumulatesEmissionTimesOpacity()
    {
        using var renderer = new D3D12Scene3DRenderer(fixture.RequireProvider());
        renderer.SetScene(TestScenes.Snapshot(volumes: [Cube(0.5f, new Vector3(1f, 0.5f, 0f))]));

        var image = TestScenes.RenderLinear(renderer, Front, 64, 64, EnvironmentPreset.StageLights, transparent: true);
        TestScenes.SaveArtifact(image, "volume-emissive");

        // ∫ σE·e^(−σt) dt over the path = E·(1 − e^(−σL)).
        var opacity = 1f - MathF.Exp(-1f);
        var centre = TestScenes.Mean(image, 31, 31, 2, 2);
        Assert.Equal(opacity, centre.X, 0.015f);
        Assert.Equal(0.5f * opacity, centre.Y, 0.01f);
        Assert.Equal(opacity, centre.W, 0.01f);
    }

    [Fact]
    public void Pick_ReturnsThePrimTheSurfacePointAndItsNormal()
    {
        using var renderer = new D3D12Scene3DRenderer(fixture.RequireProvider());
        renderer.SetScene(TestScenes.Snapshot([TestScenes.Sphere("/World/Ball")], [PbrRenderTests.Diffuse(new Vector3(0.5f))], PbrRenderTests.Bind("/World/Ball")));
        renderer.Render(Request());

        foreach (var pixel in new[] { new PointD(32, 32), new PointD(41.5, 27.25) })
        {
            var hit = renderer.Pick(pixel, PickMode.Group);

            Assert.NotNull(hit);
            Assert.Equal("/World/Ball", hit.PrimPath);
            Assert.Null(hit.SubsetPath);
            Assert.Equal("/Looks/Diffuse", hit.MaterialPath);
            var expected = IntersectUnitSphere(Front.GetRay(pixel, Viewport));
            Assert.True(Vector3.Distance(expected, hit.WorldPosition) < 0.04f, $"Position {hit.WorldPosition} vs {expected}.");
            Assert.True(Vector3.Dot(Vector3.Normalize(expected), hit.WorldNormal) > 0.995f, $"Normal {hit.WorldNormal} vs {expected}.");
        }

        Assert.Null(renderer.Pick(new PointD(1, 1), PickMode.Group));
        Assert.Null(renderer.Pick(new PointD(-5, 10), PickMode.Group));
    }

    [Fact]
    public void Pick_ResolvesSubsetsAndMaterialsInTheFinerModes()
    {
        Vector3[] positions = [new(-1, -1, 0), new(0, -1, 0), new(0, 1, 0), new(-1, 1, 0), new(1, -1, 0), new(1, 1, 0)];
        MeshPart[] parts = [new(0, 6, "/Looks/A", "/World/Card/Left"), new(6, 6, "/Looks/B", "/World/Card/Right")];
        var card = new SceneMesh("/World/Card", positions, [0, 1, 2, 0, 2, 3, 1, 4, 5, 1, 5, 2], parts);
        using var renderer = new D3D12Scene3DRenderer(fixture.RequireProvider());
        renderer.SetScene(TestScenes.Snapshot([card], [PbrRenderTests.Diffuse(Vector3.One, "/Looks/A"), PbrRenderTests.Diffuse(Vector3.One, "/Looks/B")]));
        renderer.Render(Request());

        var left = renderer.Pick(new PointD(22, 32), PickMode.SubMesh);
        var right = renderer.Pick(new PointD(42, 32), PickMode.Material);
        var group = renderer.Pick(new PointD(42, 32), PickMode.Group);

        Assert.Equal(("/World/Card", "/World/Card/Left", "/Looks/A"), (left!.PrimPath, left.SubsetPath, left.MaterialPath));
        Assert.Equal(("/World/Card/Right", "/Looks/B"), (right!.SubsetPath, right.MaterialPath));
        Assert.Equal("/World/Card", group!.PrimPath);
        Assert.Null(group.SubsetPath);
        Assert.Equal(0f, right.WorldPosition.Z, 0.02f);
        Assert.True(right.WorldNormal.Z > 0.99f);
    }

    [Fact]
    public void Pick_FindsSplatCloudsAndVolumes()
    {
        var dc = 0.5f / SplatMath.ShC0;
        var cloud = new SceneSplatCloud("/World/Splat", [new Vector3(-1, 0, 0)], [new Vector3(0.3f)], [Quaternion.Identity], [1f], 0, [dc, dc, dc]);
        var volume = Cube(1f, Vector3.Zero, "/World/Smoke", Matrix4x4.CreateScale(1f / 32f) * Matrix4x4.CreateTranslation(0.75f, -0.25f, -0.25f));
        using var renderer = new D3D12Scene3DRenderer(fixture.RequireProvider());
        renderer.SetScene(TestScenes.Snapshot(splats: [cloud], volumes: [volume]));
        renderer.Render(Request());

        Assert.True(Front.TryProject(new Vector3(-1, 0, 0), Viewport, out var splatPixel, out _));
        Assert.True(Front.TryProject(new Vector3(1, 0, 0.25f), Viewport, out var volumePixel, out _));
        var splat = renderer.Pick(splatPixel, PickMode.Group);
        var smoke = renderer.Pick(volumePixel, PickMode.Group);

        Assert.Equal("/World/Splat", splat?.PrimPath);
        Assert.Equal(0f, splat!.WorldPosition.Z, 0.05f);
        Assert.Equal("/World/Smoke", smoke?.PrimPath);
        Assert.Equal(0.25f, smoke!.WorldPosition.Z, 0.02f);
        Assert.True(smoke.WorldNormal.Z > 0.99f);
    }

    internal static Scene3DFrameRequest Request(IReadOnlyList<string>? selection = null, GizmoOverlay? gizmo = null, RendererBackend3D backend = RendererBackend3D.Direct3D12Pbr, EnvironmentPreset environment = EnvironmentPreset.Neutral)
        => new(Front, Viewport, 0, TestScenes.Settings, environment, backend, selection ?? [], gizmo) { ShowGrid = false };

    /// <summary>A 16³ unit-density cube spanning [−1, 1]³ (or the given placement).</summary>
    private static SceneVolume Cube(float densityScale, Vector3 emission, string path = "/World/Fog", Matrix4x4? worldFromIndex = null)
    {
        var density = Enumerable.Repeat(1f, 16 * 16 * 16).ToArray();
        var placement = worldFromIndex ?? (Matrix4x4.CreateScale(1f / 8f) * Matrix4x4.CreateTranslation(-1, -1, -1));
        return new SceneVolume(path, new VolumeDimensions(16, 16, 16), density, placement, null, new VolumeMaterial(densityScale, Vector3.Zero, emission));
    }

    private static Vector3 IntersectUnitSphere(Ray3D ray)
    {
        var b = Vector3.Dot(ray.Origin, ray.Direction);
        var c = ray.Origin.LengthSquared() - 1f;
        var t = -b - MathF.Sqrt((b * b) - c);
        return ray.Origin + (ray.Direction * t);
    }
}
