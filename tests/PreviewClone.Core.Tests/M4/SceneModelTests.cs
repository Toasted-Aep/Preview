using System.Numerics;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Scene3D;

namespace PreviewClone.Core.Tests.M4;

public sealed class SceneModelTests
{
    [Fact]
    public void ScenePath_AcceptsOnlyAbsoluteIdentifierPaths()
    {
        foreach (var valid in new[] { "/", "/World", "/World/Chair_1", "/_x/Ünïcode" })
        {
            Assert.True(ScenePath.IsValidPrimPath(valid), valid);
        }

        foreach (var invalid in new[] { null, "", "World", "/A/", "/A//B", "/1abc", "/A.b", "/A{v=x}", "/A B" })
        {
            Assert.False(ScenePath.IsValidPrimPath(invalid), invalid);
        }

        Assert.Throws<ArgumentException>(() => ScenePath.Validate("/", "p"));
        Assert.Equal("/", ScenePath.Validate("/", "p", allowRoot: true));
    }

    [Fact]
    public void ScenePath_NavigatesParentsNamesAndDescendants()
    {
        Assert.Equal("/A", ScenePath.GetParent("/A/B"));
        Assert.Equal("/", ScenePath.GetParent("/A"));
        Assert.Null(ScenePath.GetParent("/"));
        Assert.Equal("B", ScenePath.GetName("/A/B"));
        Assert.Equal("/A", ScenePath.Append("/", "A"));
        Assert.Equal("/A/B", ScenePath.Append("/A", "B"));
        Assert.True(ScenePath.IsDescendantOf("/A/B", "/A"));
        Assert.True(ScenePath.IsDescendantOf("/A", "/"));
        Assert.False(ScenePath.IsDescendantOf("/AB", "/A"));
        Assert.False(ScenePath.IsDescendantOf("/A", "/A"));
        Assert.True(ScenePath.IsDescendantOf("/A", "/A", includeSelf: true));
    }

    [Fact]
    public void ScenePath_DuplicateNamesFollowTheCopySequence()
    {
        Assert.Equal("Chair_copy", ScenePath.MakeUniqueSiblingName("Chair", ["Table"]));
        Assert.Equal("Chair_copy2", ScenePath.MakeUniqueSiblingName("Chair", ["Chair", "Chair_copy"]));
        Assert.Equal("Chair_copy3", ScenePath.MakeUniqueSiblingName("Chair", ["Chair_copy", "Chair_copy2"]));
    }

    [Fact]
    public void BoundingBox_UnionsAndTransformsCorners()
    {
        var box = BoundingBox3D.FromPoints([new(0, 0, 0), new(1, 2, 3)]);
        Assert.True(BoundingBox3D.Empty.IsEmpty);
        Assert.Equal(box, BoundingBox3D.Empty.Union(box));
        Assert.Equal(new Vector3(0.5f, 1f, 1.5f), box.Center);

        var moved = box.Transform(Matrix4x4.CreateRotationZ(MathF.PI / 2) * Matrix4x4.CreateTranslation(10, 0, 0));

        AssertNear(new Vector3(8, 0, 0), moved.Min);
        AssertNear(new Vector3(10, 1, 3), moved.Max);
        Assert.True(BoundingBox3D.Empty.Transform(Matrix4x4.Identity).IsEmpty);
    }

    [Fact]
    public void SceneMesh_ValidatesIndicesAttributesAndParts()
    {
        Vector3[] positions = [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)];
        var mesh = new SceneMesh("/World/Tri", positions, [0, 1, 2], normals: [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ]);

        Assert.Equal(1, mesh.TriangleCount);
        Assert.Equal(new MeshPart(0, 3), Assert.Single(mesh.Parts));
        Assert.Equal(new Vector3(1, 1, 0), mesh.Bounds.Max);
        Assert.Throws<ArgumentException>(() => new SceneMesh("/T", positions, [0, 1, 3]));
        Assert.Throws<ArgumentException>(() => new SceneMesh("/T", positions, [0, 1]));
        Assert.Throws<ArgumentException>(() => new SceneMesh("/T", positions, [0, 1, 2], uv0: [Vector2.Zero]));
        Assert.Throws<ArgumentException>(() => new SceneMesh("/T", positions, [0, 1, 2], parts: [new MeshPart(0, 6)]));
        Assert.Throws<ArgumentException>(() => new SceneMesh("T", positions, [0, 1, 2]));
    }

    [Fact]
    public void SceneSplatCloud_ValidatesCountsAndNormalisesRotations()
    {
        var cloud = new SceneSplatCloud(
            "/Splats",
            [Vector3.Zero, Vector3.One],
            [Vector3.One, new Vector3(0.5f)],
            [new Quaternion(0, 0, 0, 2), Quaternion.Identity],
            [0.5f, 1f],
            1,
            new float[2 * 4 * 3]);

        Assert.Equal(2, cloud.Count);
        Assert.Equal(Quaternion.Identity, cloud.Rotations[0]);
        Assert.Equal(12, cloud.GetShCoefficients(1).Length);
        Assert.Throws<ArgumentException>(() => new SceneSplatCloud("/S", [Vector3.Zero], [Vector3.One], [Quaternion.Identity], [1f], 1, new float[3]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SceneSplatCloud("/S", [Vector3.Zero], [Vector3.One], [Quaternion.Identity], [1.5f], 0, new float[3]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SceneSplatCloud("/S", [Vector3.Zero], [Vector3.One], [default], [1f], 0, new float[3]));
    }

    [Fact]
    public void SceneVolume_DerivesVoxelSizeAndBoundsAndChecksGridLength()
    {
        var dims = new VolumeDimensions(2, 3, 4);
        var worldFromIndex = Matrix4x4.CreateScale(0.5f) * Matrix4x4.CreateTranslation(1, 0, 0);
        var volume = new SceneVolume("/Smoke", dims, new float[24], worldFromIndex);

        Assert.Equal(24, dims.VoxelCount);
        AssertNear(new Vector3(0.5f), volume.VoxelSizeWorld);
        AssertNear(new Vector3(1, 0, 0), volume.Bounds.Min);
        AssertNear(new Vector3(2, 1.5f, 2), volume.Bounds.Max);
        Assert.Equal(96, volume.ByteSize);
        Assert.Throws<ArgumentException>(() => new SceneVolume("/Smoke", dims, new float[23], worldFromIndex));
        Assert.Throws<InvalidOperationException>(() => new SceneVolume("/Lazy", dims, () => new float[5], worldFromIndex).LoadDensity());
    }

    [Fact]
    public void SceneStageInfo_ValidatesOnConstructionAndWith()
    {
        var stage = Stage(0, 48);

        Assert.True(stage.HasTimeRange);
        Assert.False(Stage(5, 5).HasTimeRange);
        Assert.Throws<ArgumentOutOfRangeException>(() => Stage(10, 5));
        Assert.Throws<ArgumentOutOfRangeException>(() => stage with { MetersPerUnit = 0 });
        Assert.Throws<ArgumentOutOfRangeException>(() => stage with { LayerCount = 0 });
        Assert.Empty(stage.Warnings);
    }

    [Fact]
    public void SceneCamera_FilmBackFovAndPrimSpecRoundTrip()
    {
        var camera = new SceneCamera("/Cams/Hero") { Kind = CameraKind.Immersive, ConvergenceDistance = 500, ResolutionWidth = 2000, ResolutionHeight = 1000 };

        Assert.Equal(2 * Math.Atan(15.2908 / 100.0), camera.VerticalFovRadians, 12);
        var spec = camera.ToPrimSpec(0.01);
        Assert.Equal(5.0, spec.ConvergenceDistance, 12);
        var back = SceneCamera.FromPrimSpec(spec, 0.01);
        Assert.Equal(500, back.ConvergenceDistance, 9);
        Assert.Equal(CameraKind.Immersive, back.Kind);
        Assert.Equal(15.2908 * 2, back.HorizontalApertureMm, 9);
        Assert.Throws<ArgumentOutOfRangeException>(() => camera with { FocalLengthMm = 0 });
    }

    [Fact]
    public void ScenePbrMaterial_BoundChannelsFollowTheWorkflow()
    {
        var texture = new SceneTexture("k", "pkg.usdz[textures/albedo.png]", static () => ReadOnlyMemory<byte>.Empty);
        var metallic = new ScenePbrMaterial("/Looks/M") { BaseColorTexture = texture, MetallicRoughnessTexture = texture };

        Assert.Equal(MaterialChannels.Diffuse | MaterialChannels.Specular, metallic.BoundChannels);
        Assert.Equal(MaterialChannels.Diffuse, (metallic with { UseSpecularWorkflow = true }).BoundChannels);
        Assert.Equal("albedo.png", texture.DisplayName);
        Assert.True((metallic with { Opacity = 0.5f }).IsTransparent);
        Assert.False((metallic with { Opacity = 0.5f, OpacityThreshold = 0.5f }).IsTransparent);
        Assert.Throws<ArgumentOutOfRangeException>(() => metallic with { Opacity = 1.5f });
        Assert.Throws<ArgumentOutOfRangeException>(() => metallic with { Ior = 0.5f });
    }

    [Fact]
    public void SceneSnapshot_RejectsDuplicatesAndResolvesVisibilityAndBounds()
    {
        var world = Matrix4x4.CreateTranslation(10, 0, 0);
        var snapshot = Snapshot(
            [Prim("/World"), Prim("/World/A"), Prim("/World/Hidden", PrimVisibility.Invisible), Prim("/World/Hidden/B")],
            [Cube("/World/A"), Cube("/World/Hidden/B")],
            new StaticSceneTransforms(new Dictionary<string, Matrix4x4> { ["/World/A"] = world }));

        Assert.NotNull(snapshot.FindPrim("/World/A"));
        Assert.Equal(2, snapshot.GetChildren("/World").Count);
        Assert.True(snapshot.IsEffectivelyVisible("/World/A"));
        Assert.False(snapshot.IsEffectivelyVisible("/World/Hidden/B"));
        var bounds = snapshot.ComputeWorldBounds(0);
        AssertNear(new Vector3(10, 0, 0), bounds.Min);
        AssertNear(new Vector3(11, 1, 1), bounds.Max);
        Assert.True(snapshot.ComputeWorldBounds(0, ["/World/Hidden"]).IsEmpty);
        Assert.Equal(24, snapshot.TriangleCount);
        Assert.Throws<ArgumentException>(() => Snapshot([Prim("/A"), Prim("/A")], [], StaticSceneTransforms.Identity));
    }

    [Fact]
    public void SceneLight_FollowsUsdLuxIntensitySemantics()
    {
        // Storm: an un-normalised distant light delivers radiance x solid angle of its disc.
        var sun = new SceneLight("/World/Sun", SceneLightKind.Distant) { Intensity = 50000f, AngleDegrees = 0.53f };
        var expectedSolidAngle = 2.0 * Math.PI * (1.0 - Math.Cos(0.53 * Math.PI / 360.0));
        Assert.Equal(expectedSolidAngle, sun.SolidAngle, 1e-7);
        Assert.Equal(50000.0 * expectedSolidAngle, sun.DistantIrradiance, 1e-3);
        Assert.Equal(6f, (sun with { Intensity = 3f, Exposure = 1f, Normalize = true }).DistantIrradiance, 5);
        Assert.Equal(0f, (sun with { AngleDegrees = 0f }).DistantIrradiance);

        // Area lights: the intensity is the radiance; normalised lights divide it by the emitting area.
        var panel = new SceneLight("/World/Panel", SceneLightKind.Rect) { Intensity = 8f };
        Assert.Equal(8f, panel.AreaRadiance(4f));
        Assert.Equal(2f, (panel with { Normalize = true }).AreaRadiance(4f));
        Assert.Equal(8f, (panel with { Normalize = true }).AreaRadiance(0f));
    }

    [Fact]
    public void SceneMesh_InstanceTransformsCountTowardsTrianglesAndBounds()
    {
        var instanced = new SceneMesh("/World/A", Cube("/World/A").Positions, Cube("/World/A").Indices)
        {
            InstanceTransforms = [Matrix4x4.Identity, Matrix4x4.CreateTranslation(0, 5, 0)],
        };
        var snapshot = Snapshot([Prim("/World"), Prim("/World/A")], [instanced], StaticSceneTransforms.Identity);

        Assert.Equal(24, snapshot.TriangleCount);
        Assert.Equal(6f, snapshot.ComputeWorldBounds(0).Max.Y, 5);
    }

    internal static SceneStageInfo Stage(double start, double end)
        => new(UpAxis.Y, 0.01, start, end, 24, "/World", false, 1, Format3D.Usda);

    internal static ScenePrimInfo Prim(string path, PrimVisibility visibility = PrimVisibility.Inherited)
        => new(path, "Xform", string.Empty, 0, visibility, true, false, false);

    internal static SceneMesh Cube(string path)
    {
        Vector3[] p =
        [
            new(0, 0, 0), new(1, 0, 0), new(1, 1, 0), new(0, 1, 0),
            new(0, 0, 1), new(1, 0, 1), new(1, 1, 1), new(0, 1, 1),
        ];
        uint[] i = [0, 2, 1, 0, 3, 2, 4, 5, 6, 4, 6, 7, 0, 1, 5, 0, 5, 4, 2, 3, 7, 2, 7, 6, 1, 2, 6, 1, 6, 5, 0, 4, 7, 0, 7, 3];
        return new SceneMesh(path, p, i);
    }

    internal static SceneSnapshot Snapshot(IReadOnlyList<ScenePrimInfo> prims, IReadOnlyList<SceneMesh> meshes, ISceneTransforms transforms, IReadOnlyList<SceneVolume>? volumes = null)
        => new(Stage(0, 0), prims, meshes, [], [], [], [], volumes ?? [], transforms, 1);

    internal static void AssertNear(Vector3 expected, Vector3 actual, float tolerance = 1e-4f)
        => Assert.True(Vector3.Distance(expected, actual) <= tolerance, $"Expected {expected} but got {actual}.");
}
