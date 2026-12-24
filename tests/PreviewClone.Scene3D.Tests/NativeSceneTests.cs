using System.Numerics;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Scene3D;

namespace PreviewClone.Scene3D.Tests;

/// <summary>Serialises the tests that drive the native engine (one process-wide OpenUSD, generous time budgets).</summary>
[CollectionDefinition(Name)]
public sealed class NativeCollection
{
    /// <summary>The collection name.</summary>
    public const string Name = "Native 3D engine";
}

[Collection(NativeCollection.Name)]
public sealed class NativeSceneTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SingleLayerScene_ExtractsHierarchyMeshesMaterialsCamerasAndLights()
    {
        using var temp = new TempDirectory();
        using var engine = NativeTestEnvironment.CreateEngine();
        NativeTestEnvironment.RequireNative(engine);
        var (document, session) = await NativeTestEnvironment.OpenAsync(engine, UsdFixtures.WriteScene(temp));
        await using var _ = document;
        var snapshot = session.Snapshot;

        var info = snapshot.StageInfo;
        Assert.Equal((UpAxis.Y, 0.01, 0.0, 10.0, 24.0, "/World", false, 1), (info.UpAxis, info.MetersPerUnit, info.StartTimeCode, info.EndTimeCode, info.TimeCodesPerSecond, info.DefaultPrimPath, info.IsMultiLayer, info.LayerCount));
        Assert.Empty(session.Warnings);
        Assert.Equal(Scene3DEditMode.EditInPlace, session.EditPolicy);
        Assert.Equal(PersistenceMode.ExplicitSave, document.PersistenceMode);
        Assert.Equal(0, session.TimeCode);
        Assert.Equal(10, document.GetViewState<Scene3DViewState>().Animation!.EndTime);

        var quad = snapshot.FindPrim("/World/Quad")!;
        Assert.Equal(("Mesh", "/World/Looks/Red", "/World"), (quad.TypeName, quad.MaterialBindingPath, quad.ParentPath));
        Assert.Equal("assembly", snapshot.FindPrim("/World")!.Kind);
        Assert.Equal(PrimVisibility.Invisible, snapshot.FindPrim("/World/Hidden")!.Visibility);
        Assert.False(snapshot.IsEffectivelyVisible("/World/Hidden"));

        var mesh = snapshot.Meshes.Single(m => m.PrimPath == "/World/Quad");
        Assert.Equal(4, mesh.TriangleCount);
        Assert.Contains(mesh.Parts, p => p.MaterialPath == "/World/Looks/Textured" && p.SubsetPath == "/World/Quad/Right");
        Assert.Contains(mesh.Parts, p => p.MaterialPath == "/World/Looks/Red" && p.SubsetPath is null);
        Assert.Equal(new Vector3(5, 0, 0), snapshot.Transforms.GetWorld("/World/Box", 0).Translation);

        var red = snapshot.FindMaterial("/World/Looks/Red")!;
        Assert.Equal((new Vector3(1, 0, 0), 0.5f, 0.25f), (red.BaseColor, red.Metallic, red.Roughness));
        var texture = snapshot.FindMaterial("/World/Looks/Textured")!.BaseColorTexture!;
        Assert.Equal((TextureWrap.Repeat, TextureWrap.Clamp), (texture.WrapS, texture.WrapT));
        Assert.True(texture.LoadBytes().Span.StartsWith(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G' }));

        var camera = Assert.Single(snapshot.Cameras);
        Assert.Equal(("/World/Cam", 35.0), (camera.Path, camera.FocalLengthMm));
        Assert.Equal(0.1, camera.ClippingNear, 5);
        Assert.Contains(snapshot.Lights, l => l is { Path: "/World/Bulb", Kind: SceneLightKind.Sphere, Intensity: 10 });
        Assert.Contains(snapshot.Lights, l => l is { Path: "/World/Sun", Kind: SceneLightKind.Distant, Intensity: 3 });
    }

    [Fact]
    public async Task InheritsInstancingAndPointInstancer_AreComposed()
    {
        using var temp = new TempDirectory();
        using var engine = NativeTestEnvironment.CreateEngine();
        NativeTestEnvironment.RequireNative(engine);
        var (document, session) = await NativeTestEnvironment.OpenAsync(engine, UsdFixtures.WriteScene(temp));
        await using var _ = document;
        var snapshot = session.Snapshot;

        // The class gives the cube its size 3.
        Assert.Equal(new Vector3(3), snapshot.Meshes.Single(m => m.PrimPath == "/World/Inherited").Bounds.Size);

        // Instanceable internal references expose instance proxies, each with its own placement.
        Assert.True(snapshot.FindPrim("/World/InstanceA/Tri")!.IsInstanceProxy);
        Assert.Equal(-5f, snapshot.Transforms.GetWorld("/World/InstanceA/Tri", 0).Translation.X);
        Assert.Equal(-8f, snapshot.Transforms.GetWorld("/World/InstanceB/Tri", 0).Translation.X);

        // The PointInstancer prototype is drawn three times.
        var prototype = snapshot.Meshes.Single(m => m.PrimPath == "/World/Scatter/Protos/Tri");
        Assert.Equal(3, prototype.InstanceCount);
        Assert.Equal(4 + 12 + 12 + 1 + 1 + 3 + 8 + 1 + 1, snapshot.TriangleCount);
    }

    [Fact]
    public async Task Subdivision_IsRefinedAtTheEngineRefineLevel()
    {
        using var temp = new TempDirectory();
        var path = UsdFixtures.WriteScene(temp);
        using var level0 = new Scene3DEngine(new Scene3DEngineOptions { NativeDirectory = NativeTestEnvironment.NativeDirectory, RefineLevel = 0 });
        using var level2 = new Scene3DEngine(new Scene3DEngineOptions { NativeDirectory = NativeTestEnvironment.NativeDirectory, RefineLevel = 2 });
        NativeTestEnvironment.RequireNative(level0);

        var (d0, s0) = await NativeTestEnvironment.OpenAsync(level0, path);
        var (d2, s2) = await NativeTestEnvironment.OpenAsync(level2, path);
        await using var a = d0;
        await using var b = d2;

        Assert.Equal(2, s0.Snapshot.Meshes.Single(m => m.PrimPath == "/World/Subdiv").TriangleCount);
        Assert.Equal(32, s2.Snapshot.Meshes.Single(m => m.PrimPath == "/World/Subdiv").TriangleCount);
    }

    [Fact]
    public async Task SetTime_ReextractsOnlyTimeVaryingTransforms_AndReusesStaticGeometry()
    {
        using var temp = new TempDirectory();
        using var engine = NativeTestEnvironment.CreateEngine();
        NativeTestEnvironment.RequireNative(engine);
        var (document, session) = await NativeTestEnvironment.OpenAsync(engine, UsdFixtures.WriteScene(temp));
        await using var _ = document;
        var before = session.Snapshot;
        var changes = new List<SceneChange>();
        session.Changed += (_, change) => changes.Add(change);

        await session.SetTimeAsync(5, Ct);
        await session.SetTimeAsync(5, Ct);

        var change = Assert.Single(changes);
        Assert.Equal(new[] { "/World/Animated/Tri" }, change.ChangedPrims);
        Assert.Equal(SceneChangeKind.Transform, change.Kind);
        var after = session.Snapshot;
        Assert.Equal(change.Revision, after.Revision);
        Assert.Equal(5f, after.Transforms.GetWorld("/World/Animated/Tri", 5).Translation.X, 4);
        Assert.True(after.Transforms.IsTimeVarying("/World/Animated/Tri"));
        Assert.Same(before.Meshes.Single(m => m.PrimPath == "/World/Box"), after.Meshes.Single(m => m.PrimPath == "/World/Box"));
        Assert.Same(before.Meshes.Single(m => m.PrimPath == "/World/Animated/Tri"), after.Meshes.Single(m => m.PrimPath == "/World/Animated/Tri"));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => session.SetTimeAsync(double.NaN, Ct));
    }

    [Fact]
    public async Task SkelAnimation_SetTime_ReextractsTheSkinnedMeshOnly()
    {
        using var temp = new TempDirectory();
        using var engine = NativeTestEnvironment.CreateEngine();
        NativeTestEnvironment.RequireNative(engine);
        var (document, session) = await NativeTestEnvironment.OpenAsync(engine, temp.Write("skel.usda", UsdFixtures.SkelUsda));
        await using var _ = document;
        var before = session.Snapshot;
        SceneChange? change = null;
        session.Changed += (_, c) => change = c;

        await session.SetTimeAsync(1, Ct);

        Assert.NotNull(change);
        // Playback re-poses vertices; it must not look like a change of the hierarchy (which rebuilds the sidebar every frame).
        Assert.True(change.Has(SceneChangeKind.Geometry));
        Assert.False(change.Has(SceneChangeKind.Topology));
        Assert.Contains("/Rig/Arm", change.ChangedPrims);
        var arm0 = before.Meshes.Single(m => m.PrimPath == "/Rig/Arm");
        var arm1 = session.Snapshot.Meshes.Single(m => m.PrimPath == "/Rig/Arm");
        Assert.NotSame(arm0, arm1);

        // The tip joint turns 90° about Z around (0, 1, 0): (1, 1, 0) -> (0, 2, 0).
        Assert.Equal(new Vector3(1, 1, 0), arm0.Positions[1]);
        Assert.Equal(0f, arm1.Positions[1].X, 3);
        Assert.Equal(2f, arm1.Positions[1].Y, 3);
        Assert.Same(before.Meshes.Single(m => m.PrimPath == "/Rig/Static/Box"), session.Snapshot.Meshes.Single(m => m.PrimPath == "/Rig/Static/Box"));
    }

    [Fact]
    public async Task SeparateScalarMaps_KeepTheirTextureAndChannel()
    {
        using var temp = new TempDirectory();
        using var engine = NativeTestEnvironment.CreateEngine();
        NativeTestEnvironment.RequireNative(engine);
        foreach (var name in new[] { "rough", "metal", "alpha", "ao", "orm" })
        {
            temp.Write(name + ".png", Fixtures.Png(4, 4));
        }

        var (document, session) = await NativeTestEnvironment.OpenAsync(engine, temp.Write("maps.usda", UsdFixtures.ScalarMapsUsda));
        await using var _ = document;

        var separate = session.Snapshot.FindMaterial("/World/Looks/Separate")!;
        Assert.Null(separate.MetallicRoughnessTexture);
        Assert.Contains("rough.png", separate.RoughnessTexture!.DisplayName, StringComparison.Ordinal);
        Assert.Contains("metal.png", separate.MetallicTexture!.DisplayName, StringComparison.Ordinal);
        Assert.Equal((TextureChannel.Red, TextureChannel.Red), (separate.RoughnessChannel, separate.MetallicChannel));
        Assert.Equal((TextureChannel.Red, TextureChannel.Green), (separate.OpacityChannel, separate.OcclusionChannel));

        var roughOnly = session.Snapshot.FindMaterial("/World/Looks/RoughOnly")!;
        Assert.NotNull(roughOnly.EffectiveRoughnessTexture);
        Assert.Null(roughOnly.EffectiveMetallicTexture);
        Assert.Equal(1f, roughOnly.Metallic);

        var packed = session.Snapshot.FindMaterial("/World/Looks/Packed")!;
        Assert.NotNull(packed.MetallicRoughnessTexture);
        Assert.Equal((TextureChannel.Green, TextureChannel.Blue), (packed.EffectiveRoughnessChannel, packed.EffectiveMetallicChannel));
        Assert.DoesNotContain(session.Snapshot.StageInfo.Warnings, w => w.Contains("metallic", StringComparison.OrdinalIgnoreCase));

        Assert.False(session.Snapshot.FindPrim("/World/Looks/Packed")!.IsImageable);
        Assert.True(session.Snapshot.FindPrim("/World/A")!.IsImageable);
    }

    [Fact]
    public async Task DomeLights_CarryTheirTextureAndPole_AndUnsupportedLayoutsWarn()
    {
        using var temp = new TempDirectory();
        using var engine = NativeTestEnvironment.CreateEngine();
        NativeTestEnvironment.RequireNative(engine);
        temp.Write("sky.png", Fixtures.Png(8, 4));
        var (document, session) = await NativeTestEnvironment.OpenAsync(engine, temp.Write("domes.usda", """
            #usda 1.0
            (
                defaultPrim = "World"
                upAxis = "Z"
            )

            def Xform "World"
            {
                def DomeLight "Classic"
                {
                    asset inputs:texture:file = @./sky.png@
                    float inputs:intensity = 2
                }

                def DomeLight_1 "FollowsTheStage"
                {
                    asset inputs:texture:file = @./sky.png@
                    token inputs:texture:format = "latlong"
                }

                def DomeLight_1 "FixedY"
                {
                    asset inputs:texture:file = @./sky.png@
                    uniform token poleAxis = "Y"
                }

                def DomeLight "Ball"
                {
                    asset inputs:texture:file = @./sky.png@
                    token inputs:texture:format = "mirroredBall"
                }
            }
            """));
        await using var _ = document;
        var lights = session.Snapshot.Lights.ToDictionary(l => l.Path);

        Assert.All(lights.Values, l => Assert.Equal(SceneLightKind.Dome, l.Kind));
        Assert.Equal(0x89, lights["/World/Classic"].DomeTexture!.LoadBytes().Span[0]);
        Assert.Equal(2f, lights["/World/Classic"].EffectiveIntensity);
        Assert.Equal(UpAxis.Y, lights["/World/Classic"].DomePole);
        Assert.NotNull(lights["/World/FollowsTheStage"].DomeTexture);
        Assert.Equal(UpAxis.Z, lights["/World/FollowsTheStage"].DomePole);
        Assert.Equal(UpAxis.Y, lights["/World/FixedY"].DomePole);
        Assert.Null(lights["/World/Ball"].DomeTexture);
        Assert.Contains(session.Snapshot.StageInfo.Warnings, w => w.Contains("/World/Ball", StringComparison.Ordinal) && w.Contains("mirroredBall", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Composition_SublayerReferencePayloadAndVariantSelection()
    {
        using var temp = new TempDirectory();
        using var engine = NativeTestEnvironment.CreateEngine();
        NativeTestEnvironment.RequireNative(engine);
        var (document, session) = await NativeTestEnvironment.OpenAsync(engine, UsdFixtures.WriteComposed(temp));
        var snapshot = session.Snapshot;

        Assert.True(snapshot.StageInfo.IsMultiLayer);
        Assert.Equal(4, snapshot.StageInfo.LayerCount);
        Assert.Equal((UpAxis.Z, 1.0), (snapshot.StageInfo.UpAxis, snapshot.StageInfo.MetersPerUnit));
        Assert.Equal(Scene3DEditMode.ForkOnFirstEdit, session.EditPolicy);
        Assert.True(Assert.IsType<Scene3DState>(document.Payload).IsMultiLayerUsd);
        Assert.Equal("Cube", snapshot.FindPrim("/Root/FromSub")!.TypeName);
        Assert.True(snapshot.FindPrim("/Root/Ref")!.IsFileReferenceRoot);
        Assert.Equal("Sphere", snapshot.FindPrim("/Root/Ref/Geo")!.TypeName);
        Assert.Equal("Cone", snapshot.FindPrim("/Root/Payloaded/Geo")!.TypeName);
        Assert.Equal(4f, snapshot.Transforms.GetWorld("/Root/Payloaded/Geo", 0).Translation.Z);
        Assert.Equal(3, snapshot.Meshes.Count);

        // Switching the authored variant selection composes the other variant (the closed stage released its layers).
        await document.DisposeAsync();
        File.WriteAllText(temp.File("root.usda"), UsdFixtures.ComposedRoot("cube"));
        var (switched, switchedSession) = await NativeTestEnvironment.OpenAsync(engine, temp.File("root.usda"));
        await using var __ = switched;
        Assert.Equal("Cube", switchedSession.Snapshot.FindPrim("/Root/Ref/Geo")!.TypeName);
        Assert.Equal(12, switchedSession.Snapshot.Meshes.Single(m => m.PrimPath == "/Root/Ref/Geo").TriangleCount);
    }

    [Fact]
    public async Task LazyQueries_ListChildrenAndTimeVaryingProperties()
    {
        using var temp = new TempDirectory();
        using var engine = NativeTestEnvironment.CreateEngine();
        NativeTestEnvironment.RequireNative(engine);
        var (document, session) = await NativeTestEnvironment.OpenAsync(engine, UsdFixtures.WriteScene(temp));
        await using var _ = document;

        var children = await session.GetPrimChildrenAsync("/World", Ct);
        var properties = await session.GetPrimPropertiesAsync("/World/Animated", Ct);
        var transform = await session.GetTransformAsync("/World/Box", Ct);

        Assert.Equal(session.Snapshot.FindPrim("/World")!.ChildCount, children.Count);
        Assert.Equal("/World/Quad", children[0].Path);
        Assert.Contains(properties, p => p.Name == "xformOp:translate" && p.IsTimeVarying);
        Assert.Equal(new Vector3(5, 0, 0), transform.Translate);
        Assert.Equal("/", (await session.GetPrimChildrenAsync(ScenePath.Root, Ct)).Select(p => p.ParentPath).Distinct().Single());
        await Assert.ThrowsAsync<ArgumentException>(() => session.GetPrimChildrenAsync("not a path", Ct));
    }

    [Fact]
    public async Task SecurityGuard_RefusesUncAndHttpReferences_WithWarnings()
    {
        using var temp = new TempDirectory();
        using var engine = NativeTestEnvironment.CreateEngine();
        NativeTestEnvironment.RequireNative(engine);
        var (document, session) = await NativeTestEnvironment.OpenAsync(engine, temp.Write("guard.usda", UsdFixtures.GuardUsda));
        await using var _ = document;

        Assert.Contains("Skipped 2 external references (network, device or URL paths).", session.Warnings);
        Assert.Contains(session.Warnings, w => w.Contains(@"\\pv3d-guard-test.invalid\share", StringComparison.Ordinal));
        Assert.Contains(session.Warnings, w => w.Contains("http://pv3d-guard-test.invalid", StringComparison.Ordinal));
        Assert.Equal("/Root/Local", Assert.Single(session.Snapshot.Meshes).PrimPath);
        Assert.Equal(0, session.Snapshot.FindPrim("/Root/Unc")!.ChildCount);
    }

    [Fact]
    public async Task TriangleBudget_KeepsTheFirstMeshes_AndWarns()
    {
        using var temp = new TempDirectory();
        using var engine = NativeTestEnvironment.CreateEngine(SceneBudget.Default with { MaxTriangles = 30 });
        NativeTestEnvironment.RequireNative(engine);
        var (document, session) = await NativeTestEnvironment.OpenAsync(engine, temp.Write("grid.usda", UsdFixtures.GridUsda(10)));
        await using var _ = document;

        Assert.Equal("/GridA", Assert.Single(session.Snapshot.Meshes).PrimPath);
        Assert.Equal(20, session.Snapshot.TriangleCount);
        Assert.Contains((SceneBudget.Default with { MaxTriangles = 30 }).CheckTriangles(40)!.Message, session.Warnings);
    }

    [Fact]
    public async Task Vdb_WrittenByTheNativeHelper_OpensAsADenseVolume()
    {
        using var temp = new TempDirectory();
        using var engine = NativeTestEnvironment.CreateEngine();
        NativeTestEnvironment.RequireNative(engine);
        var dims = new VolumeDimensions(8, 6, 4);
        var density = new float[dims.VoxelCount];
        for (var i = 0; i < density.Length; i++)
        {
            density[i] = i % 3 == 0 ? 0.75f : 0f;
        }

        var path = temp.File("cloud.vdb");
        await engine.WriteDenseVdbAsync(path, dims, density, 0.5, new Vector3(1, 2, 3), ct: Ct);
        var (document, session) = await NativeTestEnvironment.OpenAsync(engine, path);
        await using var _ = document;

        var volume = Assert.Single(session.Snapshot.Volumes);
        Assert.True(Assert.IsType<Scene3DState>(document.Payload).HasVolumetrics);
        Assert.Equal(Scene3DEditMode.ForkOnFirstEdit, session.EditPolicy);
        Assert.Equal(0.5f, volume.VoxelSizeWorld.X, 4);
        var loaded = volume.LoadDensity();
        Assert.Equal(volume.Dimensions.VoxelCount, loaded.Length);
        Assert.Equal(density.Count(d => d > 0), loaded.Count(d => d > 0.5f));
        Assert.Equal(0.75f, loaded.Max(), 4);
    }

    [Fact]
    public async Task ExportedUsdcAndUsdz_ReopenWithTheSameScene()
    {
        using var temp = new TempDirectory();
        using var engine = NativeTestEnvironment.CreateEngine();
        NativeTestEnvironment.RequireNative(engine);
        var (document, session) = await NativeTestEnvironment.OpenAsync(engine, UsdFixtures.WriteScene(temp));
        await using var _ = document;
        var expected = session.Snapshot;
        Directory.CreateDirectory(temp.File("out"));

        await session.ExportUsdAsync(temp.File("out/scene.usdc"), new UsdExportOptions(UsdFileFormat.Usdc), Ct);
        await session.ExportUsdAsync(temp.File("out/scene.usdz"), new UsdExportOptions(UsdFileFormat.Usdz), Ct);
        await Assert.ThrowsAsync<ArgumentException>(() => session.ExportUsdAsync(temp.File("out/wrong.usda"), new UsdExportOptions(UsdFileFormat.Usdz), Ct));

        foreach (var (file, format) in new[] { ("out/scene.usdc", Format3D.Usdc), ("out/scene.usdz", Format3D.Usdz) })
        {
            Assert.Equal(format, Scene3DFormatSniffer.Sniff(File.ReadAllBytes(temp.File(file)).AsSpan(0, 64)));
            var (reopened, copy) = await NativeTestEnvironment.OpenAsync(engine, temp.File(file));
            await using var __ = reopened;
            Assert.Equal(expected.Prims.Select(p => p.Path), copy.Snapshot.Prims.Select(p => p.Path));
            Assert.Equal(expected.TriangleCount, copy.Snapshot.TriangleCount);
            Assert.NotNull(copy.Snapshot.FindMaterial("/World/Looks/Textured")!.BaseColorTexture);
            Assert.Equal(format, copy.SourceFormat);
        }
    }

    [Theory]
    [InlineData("garbled")]
    [InlineData("truncated")]
    [InlineData("empty-zip")]
    public async Task CorruptUsdFiles_FailToOpenWithAnError(string kind)
    {
        using var temp = new TempDirectory();
        using var engine = NativeTestEnvironment.CreateEngine();
        NativeTestEnvironment.RequireNative(engine);
        string path;
        switch (kind)
        {
            case "garbled":
                path = temp.Write("bad.usda", "#usda 1.0\ndef Xform \"A\" { double3 xformOp:translate = (1, 2,\n}}} @@@");
                break;
            case "truncated":
                var (source, session) = await NativeTestEnvironment.OpenAsync(engine, UsdFixtures.WriteScene(temp));
                await session.ExportUsdAsync(temp.File("full.usdc"), new UsdExportOptions(UsdFileFormat.Usdc), Ct);
                await source.DisposeAsync();
                var bytes = File.ReadAllBytes(temp.File("full.usdc"));
                path = temp.Write("cut.usdc", bytes[..(bytes.Length / 2)]);
                break;
            default:
                path = temp.Write("empty.usdz", new byte[] { 0x50, 0x4B, 0x05, 0x06, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 });
                break;
        }

        var error = await Assert.ThrowsAnyAsync<Exception>(() => engine.OpenAsync(new FileDocumentSource(path), DocumentOpenOptions.Default, Ct));
        Assert.True(error is IOException or InvalidDataException or NotSupportedException or ArgumentException, error.ToString());
        Assert.False(string.IsNullOrWhiteSpace(error.Message));
    }

    [Fact]
    public async Task StormFrame_RendersRgba16F_OrReportsWhyNot()
    {
        using var temp = new TempDirectory();
        using var engine = NativeTestEnvironment.CreateEngine();
        NativeTestEnvironment.RequireNative(engine);
        var (document, session) = await NativeTestEnvironment.OpenAsync(engine, UsdFixtures.WriteScene(temp));
        await using var _ = document;
        var camera = new CameraState(new Vector3(0, 0, 30), Vector3.Zero, Vector3.UnitY, 0.8f, 0.1f, 1000f);

        var frame = await session.RenderStormFrameAsync(new StormFrameRequest(64, 48, camera, 0, new Vector4(0, 0, 0, 1)), Ct);

        if (frame is null)
        {
            Assert.False(string.IsNullOrWhiteSpace(session.StormUnavailableReason));
            Assert.Skip("OpenUSD Storm is not available here: " + session.StormUnavailableReason);
        }

        Assert.Equal((64, 48, 64 * 48 * 8), (frame.Width, frame.Height, frame.Rgba16F.Length));
        var halves = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Half>(frame.Rgba16F.Span);
        var lit = 0;
        for (var i = 0; i < halves.Length; i += 4)
        {
            if ((float)halves[i] + (float)halves[i + 1] + (float)halves[i + 2] > 0.01f)
            {
                lit++;
            }
        }

        Assert.InRange(lit, 1, (64 * 48) - 1);
        Assert.Null(session.StormUnavailableReason);

        // The renderer's own view and reverse-Z projection give the same picture.
        var overridden = await session.RenderStormFrameAsync(
            new StormFrameRequest(64, 48, camera, 0, new Vector4(0, 0, 0, 1), View: camera.GetViewMatrix(), Projection: camera.GetProjectionMatrix(64f / 48f)), Ct);
        Assert.Equal(frame.Rgba16F.ToArray(), overridden!.Rgba16F.ToArray());
    }

    [Fact]
    public async Task StormFrame_IsLitByTheEnvironmentMap()
    {
        using var temp = new TempDirectory();
        using var engine = NativeTestEnvironment.CreateEngine();
        NativeTestEnvironment.RequireNative(engine);
        var (document, session) = await NativeTestEnvironment.OpenAsync(engine, UsdFixtures.WriteScene(temp));
        await using var _ = document;
        var camera = new CameraState(new Vector3(0, 0, 30), Vector3.Zero, Vector3.UnitY, 0.8f, 0.1f, 1000f);

        async Task<float> BrightnessAsync(StormEnvironment environment)
        {
            var frame = await session.RenderStormFrameAsync(new StormFrameRequest(64, 48, camera, 0, new Vector4(0, 0, 0, 1), Environment: environment), Ct);
            if (frame is null)
            {
                Assert.Skip("OpenUSD Storm is not available here: " + session.StormUnavailableReason);
            }

            var sum = 0f;
            foreach (var half in System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Half>(frame.Rgba16F.Span))
            {
                sum += (float)half;
            }

            return sum - (64 * 48); // without the opaque alpha
        }

        // A name with a space and a non-ASCII letter has to reach OpenUSD unchanged.
        var bright = temp.File("Umgebung für Storm.hdr");
        var dark = temp.File("dark.hdr");
        await File.WriteAllBytesAsync(bright, UniformHdr(129), Ct); // radiance 1
        await File.WriteAllBytesAsync(dark, UniformHdr(122), Ct);   // radiance 1/128

        var lit = await BrightnessAsync(new StormEnvironment(bright));
        var dim = await BrightnessAsync(new StormEnvironment(dark));
        var key = await BrightnessAsync(new StormEnvironment(dark, Vector3.UnitZ, new Vector3(3f)));

        Assert.True(lit > dim + 20f, $"The bright map gives {lit}, the dark one {dim}.");
        Assert.True(key > dim + 20f, $"The key light gives {key}, no key light {dim}.");

        static byte[] UniformHdr(byte exponent)
        {
            var header = "#?RADIANCE\nFORMAT=32-bit_rle_rgbe\n\n-Y 32 +X 64\n"u8;
            var file = new byte[header.Length + (32 * 64 * 4)];
            header.CopyTo(file);
            for (var i = header.Length; i < file.Length; i += 4)
            {
                (file[i], file[i + 1], file[i + 2], file[i + 3]) = (128, 128, 128, exponent);
            }

            return file;
        }
    }
}
