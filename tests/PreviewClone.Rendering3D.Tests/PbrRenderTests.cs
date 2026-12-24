using System.Numerics;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Scene3D;

namespace PreviewClone.Rendering3D.Tests;

/// <summary>Golden-ish checks of the forward PBR renderer on WARP (M4-DESIGN §5 tests).</summary>
[Collection(WarpCollection.Name)]
public sealed class PbrRenderTests(WarpFixture fixture)
{
    private static readonly CameraState Front = TestScenes.Camera(new Vector3(0, 0, 4), Vector3.Zero);

    [Fact]
    public void LitSphere_UnderTheUniformNeutralEnvironment_ShowsItsAlbedo()
    {
        // Radiance 1 everywhere: a Lambertian sphere reflects exactly its albedo (plus the albedo-independent specular term,
        // measured with a black sphere).
        var grey = Render(Diffuse(new Vector3(0.5f, 0.25f, 0.125f)), EnvironmentPreset.Neutral, "lit-sphere-neutral");
        var black = Render(Diffuse(Vector3.Zero), EnvironmentPreset.Neutral, null);

        var diffuse = TestScenes.Mean(grey, 60, 60, 8, 8) - TestScenes.Mean(black, 60, 60, 8, 8);
        Assert.Equal(0.5f, diffuse.X, 0.02f);
        Assert.Equal(0.25f, diffuse.Y, 0.012f);
        Assert.Equal(0.125f, diffuse.Z, 0.008f);
        Assert.Equal(1f, TestScenes.Pixel(grey, 64, 64).W, 0.01f);
        Assert.Equal(0.42f, TestScenes.Pixel(grey, 2, 2).X, 0.02f);
    }

    [Fact]
    public void DistantStageLight_FacingTheSurface_ScalesTheAlbedoByIrradianceOverPi()
    {
        // A distant light shining along the view direction with intensity π (irradiance π) and exposure 1 (×2): the facing
        // point shows albedo × 2 on top of the faint StageLights ambient (0.025).
        var light = new SceneLight("/World/Sun", SceneLightKind.Distant) { Intensity = MathF.PI, Exposure = 1f, Normalize = true };
        using var renderer = new D3D12Scene3DRenderer(fixture.RequireProvider());
        renderer.SetScene(TestScenes.Snapshot([TestScenes.Sphere("/World/Ball")], [Diffuse(new Vector3(0.3f))], Bind("/World/Ball"), [light]));

        var image = TestScenes.RenderLinear(renderer, Front, 64, 64, EnvironmentPreset.StageLights);

        Assert.Equal((0.3f * 2f) + (0.3f * 0.025f), TestScenes.Mean(image, 30, 30, 4, 4).X, 0.03f);
    }

    [Fact]
    public void MetalRoughGrid_IsFiniteAndSharpensWithLowerRoughness()
    {
        var meshes = new List<SceneMesh>();
        var materials = new List<ScenePbrMaterial>();
        var bindings = new Dictionary<string, string>();
        var world = new Dictionary<string, Matrix4x4>();
        for (var row = 0; row < 2; row++)
        {
            for (var column = 0; column < 4; column++)
            {
                var path = $"/World/S{row}{column}";
                meshes.Add(TestScenes.Sphere(path, 0.45f, 32, 24));
                materials.Add(new ScenePbrMaterial($"/Looks/M{row}{column}") { BaseColor = new Vector3(0.9f, 0.6f, 0.3f), Metallic = row, Roughness = 0.05f + (column * 0.3f) });
                bindings[path] = $"/Looks/M{row}{column}";
                world[path] = Matrix4x4.CreateTranslation((column - 1.5f) * 1.0f, (0.5f - row) * 1.0f, 0);
            }
        }

        using var renderer = new D3D12Scene3DRenderer(fixture.RequireProvider());
        renderer.SetScene(TestScenes.Snapshot(meshes, materials, bindings, world: world));
        var camera = TestScenes.Camera(new Vector3(0, 0, 5.5f), Vector3.Zero);
        var image = TestScenes.RenderLinear(renderer, camera, 256, 128, EnvironmentPreset.Studio);
        TestScenes.SaveArtifact(image, "metal-rough-grid");

        for (var y = 0; y < image.Height; y++)
        {
            for (var x = 0; x < image.Width; x++)
            {
                var p = TestScenes.Pixel(image, x, y);
                Assert.True(float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z), $"Non-finite pixel at {x},{y}.");
            }
        }

        // The brightest pixel within each sphere's silhouette (radius ≈ 14 px).
        var peaks = new float[2, 4];
        var centres = new (int X, int Y)[2, 4];
        for (var row = 0; row < 2; row++)
        {
            for (var column = 0; column < 4; column++)
            {
                Assert.True(camera.TryProject(world[$"/World/S{row}{column}"].Translation, new PreviewClone.Core.Geometry.SizeD(256, 128), out var c, out _));
                centres[row, column] = ((int)c.X, (int)c.Y);
                for (var dy = -11; dy <= 11; dy++)
                {
                    for (var dx = -11; dx <= 11; dx++)
                    {
                        var p = TestScenes.Pixel(image, (int)c.X + dx, (int)c.Y + dy);
                        peaks[row, column] = MathF.Max(peaks[row, column], p.X + p.Y + p.Z);
                    }
                }
            }
        }

        // Smooth surfaces reflect the bright softboxes sharply; rough ones spread them out.
        Assert.True(peaks[1, 0] > peaks[1, 3] * 1.5f, $"Metal peaks {peaks[1, 0]} vs {peaks[1, 3]}.");
        Assert.True(peaks[0, 0] > peaks[0, 3], $"Dielectric peaks {peaks[0, 0]} vs {peaks[0, 3]}.");

        // A metal tints its reflections with the base colour; a dielectric's specular stays white.
        var metal = TestScenes.Mean(image, centres[1, 1].X - 3, centres[1, 1].Y - 3, 6, 6);
        Assert.True(metal.X > metal.Z * 1.8f, $"Metal reflection {metal} is not tinted.");
    }

    [Fact]
    public void TexturedQuad_PutsTheImageTopLeftAtUvZeroOne()
    {
        // 2×2 BGRA, rows top to bottom: red, green / blue, white. USD st (0, 0) is the image's bottom-left corner.
        byte[] pixels = [0, 0, 255, 255, 0, 255, 0, 255, 255, 0, 0, 255, 255, 255, 255, 255];
        var material = new ScenePbrMaterial("/Looks/Tex")
        {
            BaseColorTexture = TestScenes.RawTexture("checker", 2, 2, pixels),
            UseSpecularWorkflow = true,
            SpecularColor = Vector3.Zero,
            Roughness = 1f,
        };
        using var renderer = new D3D12Scene3DRenderer(fixture.RequireProvider(), new TestScenes.RawCodecs());
        renderer.SetScene(TestScenes.Snapshot([TestScenes.Quad("/World/Card")], [material], Bind("/World/Card", "/Looks/Tex")));

        var image = TestScenes.RenderLinear(renderer, TestScenes.Camera(new Vector3(0, 0, 3), Vector3.Zero), 64, 64);
        TestScenes.SaveArtifact(image, "textured-quad");

        AssertDominant(TestScenes.Mean(image, 14, 14, 4, 4), 0, "top-left");
        AssertDominant(TestScenes.Mean(image, 46, 14, 4, 4), 1, "top-right");
        AssertDominant(TestScenes.Mean(image, 14, 46, 4, 4), 2, "bottom-left");
        var white = TestScenes.Mean(image, 46, 46, 4, 4);
        Assert.True(white.X > 0.8f && white.Y > 0.8f && white.Z > 0.8f, $"bottom-right {white}");
    }

    [Fact]
    public void TransparentSurfaces_BlendBackToFrontWhateverTheirOrder()
    {
        var red = Emitter("/Looks/Red", new Vector3(1, 0, 0), 0.5f);
        var blue = Emitter("/Looks/Blue", new Vector3(0, 0, 1), 0.5f);
        var near = TestScenes.Quad("/World/Near", 1f, offset: new Vector3(0, 0, 0.5f));
        var far = TestScenes.Quad("/World/Far", 1f);
        var bindings = new Dictionary<string, string> { ["/World/Near"] = "/Looks/Red", ["/World/Far"] = "/Looks/Blue" };
        using var renderer = new D3D12Scene3DRenderer(fixture.RequireProvider());

        foreach (var order in new[] { new[] { near, far }, [far, near] })
        {
            renderer.SetScene(TestScenes.Snapshot(order, [red, blue], bindings));
            var image = TestScenes.RenderLinear(renderer, TestScenes.Camera(new Vector3(0, 0, 4), Vector3.Zero), 48, 48, EnvironmentPreset.StageLights, transparent: true);
            var centre = TestScenes.Mean(image, 22, 22, 4, 4);

            // red·0.5 over (blue·0.5 over nothing).
            Assert.Equal(0.5f, centre.X, 0.03f);
            Assert.Equal(0.25f, centre.Z, 0.03f);
            Assert.Equal(0.75f, centre.W, 0.02f);
        }
    }

    [Fact]
    public void AlphaCutout_DiscardsBelowTheThresholdAndIsOpaqueAbove()
    {
        var hidden = Emitter("/Looks/Hidden", Vector3.One, 0.3f) with { OpacityThreshold = 0.5f };
        var shown = Emitter("/Looks/Shown", Vector3.One, 0.7f) with { OpacityThreshold = 0.5f };
        var left = TestScenes.Quad("/World/Left", 0.5f, offset: new Vector3(-0.7f, 0, 0));
        var right = TestScenes.Quad("/World/Right", 0.5f, offset: new Vector3(0.7f, 0, 0));
        using var renderer = new D3D12Scene3DRenderer(fixture.RequireProvider());
        renderer.SetScene(TestScenes.Snapshot([left, right], [hidden, shown], new Dictionary<string, string> { ["/World/Left"] = "/Looks/Hidden", ["/World/Right"] = "/Looks/Shown" }));

        var image = TestScenes.RenderLinear(renderer, TestScenes.Camera(new Vector3(0, 0, 4), Vector3.Zero), 64, 32, EnvironmentPreset.StageLights, transparent: true);

        Assert.Equal(0f, TestScenes.Pixel(image, 20, 16).W, 0.01f);
        var opaque = TestScenes.Pixel(image, 44, 16);
        Assert.Equal(1f, opaque.W, 0.01f);
        Assert.True(opaque.X > 0.9f, $"Cutout surface {opaque} should be fully opaque.");
    }

    [Fact]
    public async Task Cutouts_StayCutInTheShadowAndStormDepthPasses()
    {
        var hidden = Emitter("/Looks/Hidden", Vector3.One, 0.3f) with { OpacityThreshold = 0.5f };
        using var renderer = new D3D12Scene3DRenderer(fixture.RequireProvider());
        renderer.SetScene(TestScenes.Snapshot([TestScenes.Quad("/World/Card")], [hidden], Bind("/World/Card", "/Looks/Hidden")));
        renderer.SetExternalFrameProvider((request, _) => Task.FromResult<ExternalFrame?>(new ExternalFrame(request.Width, request.Height, new byte[request.Width * request.Height * 8])));

        // Studio adds the shadowed key light (cutout shadow pipeline); Storm draws our depth-only pass (cutout depth pipeline).
        var studio = TestScenes.RenderLinear(renderer, Front, 32, 32, EnvironmentPreset.Studio, transparent: true);
        var storm = await renderer.RenderToImageAsync(
            new Scene3DOfflineRequest(Front, 32, 32, 0, TestScenes.Settings, EnvironmentPreset.Studio, RendererBackend3D.OpenUsdStorm, TransparentBackground: true, OutputFormat: PixelFormatKind.Rgba16Float),
            null,
            TestContext.Current.CancellationToken);

        Assert.Equal(0f, TestScenes.Pixel(studio, 16, 16).W, 0.01f);
        Assert.Equal(Vector4.Zero, TestScenes.Pixel(storm, 16, 16));
    }

    [Fact]
    public void BackFaces_AreCulledUnlessTheMeshIsDoubleSided()
    {
        using var renderer = new D3D12Scene3DRenderer(fixture.RequireProvider());
        var behind = TestScenes.Camera(new Vector3(0, 0, -3), Vector3.Zero);
        var lookup = Bind("/World/Card");

        renderer.SetScene(TestScenes.Snapshot([TestScenes.Quad("/World/Card")], [Diffuse(new Vector3(0.8f))], lookup));
        var single = TestScenes.RenderLinear(renderer, behind, 32, 32, transparent: true);
        renderer.SetScene(TestScenes.Snapshot([TestScenes.Quad("/World/Card", doubleSided: true)], [Diffuse(new Vector3(0.8f))], lookup, revision: 2));
        var both = TestScenes.RenderLinear(renderer, behind, 32, 32, transparent: true);

        Assert.Equal(0f, TestScenes.Pixel(single, 16, 16).W, 0.01f);
        var back = TestScenes.Pixel(both, 16, 16);
        Assert.Equal(1f, back.W, 0.01f);

        // The flipped normal faces the viewer, so the back is lit like a front (albedo 0.8 under radiance 1).
        Assert.InRange(back.X, 0.75f, 0.9f);
    }

    [Fact]
    public void NormalMap_TiltsTheShadingNormalAlongTheUvTangent()
    {
        // A raw normal map tilting every normal 45° towards +U (= +X on the quad), lit by a distant light from +X that
        // grazes the flat quad: N·L goes from 0 to cos 45°.
        byte[] tilted = [218, 128, 218, 255];
        var flat = Diffuse(new Vector3(0.5f));
        var mapped = flat with { Path = "/Looks/Mapped", NormalTexture = TestScenes.RawTexture("normal", 1, 1, tilted, colorSpace: TextureColorSpace.Raw) };
        var light = new SceneLight("/World/Sun", SceneLightKind.Distant) { Intensity = MathF.PI, Normalize = true };
        var lightWorld = new Dictionary<string, Matrix4x4> { ["/World/Sun"] = Matrix4x4.CreateRotationY(MathF.PI / 2f) };
        using var renderer = new D3D12Scene3DRenderer(fixture.RequireProvider(), new TestScenes.RawCodecs());
        var camera = TestScenes.Camera(new Vector3(0, 0, 3), Vector3.Zero);

        renderer.SetScene(TestScenes.Snapshot([TestScenes.Quad("/World/Card")], [flat], Bind("/World/Card"), [light], world: lightWorld));
        var plain = TestScenes.Mean(TestScenes.RenderLinear(renderer, camera, 32, 32, EnvironmentPreset.StageLights), 14, 14, 4, 4).X;
        renderer.SetScene(TestScenes.Snapshot([TestScenes.Quad("/World/Card")], [mapped], Bind("/World/Card", "/Looks/Mapped"), [light], world: lightWorld, revision: 2));
        var bumped = TestScenes.Mean(TestScenes.RenderLinear(renderer, camera, 32, 32, EnvironmentPreset.StageLights), 14, 14, 4, 4).X;

        Assert.True(plain < 0.03f, $"The grazing light lit the flat quad: {plain}.");
        Assert.Equal(0.5f * MathF.Cos(MathF.PI / 4f), bumped, 0.05f);
    }

    [Fact]
    public void ExposureAndGamma_FollowTheViewportSettings()
    {
        using var renderer = new D3D12Scene3DRenderer(fixture.RequireProvider());
        renderer.SetScene(TestScenes.Snapshot([TestScenes.Sphere("/World/Ball")], [Emitter("/Looks/Glow", new Vector3(0.4f), 1f)], Bind("/World/Ball", "/Looks/Glow")));

        var baseline = TestScenes.Mean(TestScenes.RenderLinear(renderer, Front, 32, 32, EnvironmentPreset.StageLights), 14, 14, 4, 4).X;
        var brighter = TestScenes.Mean(TestScenes.RenderLinear(renderer, Front, 32, 32, EnvironmentPreset.StageLights, settings: TestScenes.Settings with { Exposure = 1 }), 14, 14, 4, 4).X;
        var gamma = TestScenes.Mean(TestScenes.RenderLinear(renderer, Front, 32, 32, EnvironmentPreset.StageLights, settings: TestScenes.Settings with { Gamma = 1.1 }), 14, 14, 4, 4).X;

        Assert.Equal(baseline * 2f, brighter, 0.01f);
        Assert.Equal(baseline * baseline, gamma, 0.01f);
    }

    [Fact]
    public void Emission_AndTheTransparentBackground_ReachTheOutput()
    {
        using var renderer = new D3D12Scene3DRenderer(fixture.RequireProvider());
        renderer.SetScene(TestScenes.Snapshot([TestScenes.Sphere("/World/Ball")], [Emitter("/Looks/Glow", new Vector3(2f, 1f, 0.5f), 1f)], Bind("/World/Ball", "/Looks/Glow")));

        var image = TestScenes.RenderLinear(renderer, Front, 32, 32, EnvironmentPreset.StageLights, transparent: true);

        var centre = TestScenes.Pixel(image, 16, 16);
        Assert.Equal(2f, centre.X, 0.05f);
        Assert.Equal(1f, centre.Y, 0.05f);
        Assert.Equal(0.5f, centre.Z, 0.05f);
        Assert.Equal(Vector4.Zero, TestScenes.Pixel(image, 0, 0));
    }

    [Fact]
    public void ReverseZ_KeepsTheNearestSurfaceWhateverTheDrawOrder()
    {
        var near = TestScenes.Quad("/World/Near", 0.5f, offset: new Vector3(0, 0, 0.001f));
        var far = TestScenes.Quad("/World/Far", 1f);
        var bindings = new Dictionary<string, string> { ["/World/Near"] = "/Looks/Red", ["/World/Far"] = "/Looks/Blue" };
        ScenePbrMaterial[] materials = [Emitter("/Looks/Red", new Vector3(1, 0, 0), 1f), Emitter("/Looks/Blue", new Vector3(0, 0, 1), 1f)];
        using var renderer = new D3D12Scene3DRenderer(fixture.RequireProvider());

        foreach (var order in new[] { new[] { near, far }, [far, near] })
        {
            renderer.SetScene(TestScenes.Snapshot(order, materials, bindings));
            var image = TestScenes.RenderLinear(renderer, TestScenes.Camera(new Vector3(0, 0, 900f), Vector3.Zero, 0.15f), 32, 32, EnvironmentPreset.StageLights);
            AssertDominant(TestScenes.Pixel(image, 16, 16), 0, "centre");
            AssertDominant(TestScenes.Pixel(image, 4, 16), 2, "rim");
        }
    }

    [Fact]
    public void Msaa_ResolvesSilhouetteCoverageIntoIntermediateValues()
    {
        using var renderer = new D3D12Scene3DRenderer(fixture.RequireProvider());
        renderer.SetScene(TestScenes.Snapshot([TestScenes.Sphere("/World/Ball")], [Emitter("/Looks/White", Vector3.One, 1f)], Bind("/World/Ball", "/Looks/White")));

        var image = TestScenes.RenderLinear(renderer, Front, 64, 64, EnvironmentPreset.StageLights, transparent: true);

        var partial = new HashSet<int>();
        for (var y = 0; y < 64; y++)
        {
            for (var x = 0; x < 64; x++)
            {
                var a = TestScenes.Pixel(image, x, y).W;
                if (a is > 0.05f and < 0.95f)
                {
                    partial.Add((int)MathF.Round(a * 4f));
                }
            }
        }

        // 4× MSAA: coverage of 1, 2 and 3 samples out of 4 along the silhouette.
        Assert.Superset(new HashSet<int> { 1, 2, 3 }, partial);
    }

    [Fact]
    public void StudioKeyLight_CastsACascadedShadowOnTheGround()
    {
        var ground = new SceneMesh("/World/Ground", [new(-4, 0, -4), new(4, 0, -4), new(4, 0, 4), new(-4, 0, 4)], [0, 2, 1, 0, 3, 2], normals: [Vector3.UnitY, Vector3.UnitY, Vector3.UnitY, Vector3.UnitY]);
        var box = TestScenes.Box("/World/Box", new Vector3(0, 1, 0), new Vector3(0.5f));
        using var renderer = new D3D12Scene3DRenderer(fixture.RequireProvider());
        renderer.SetScene(TestScenes.Snapshot([ground, box], [Diffuse(new Vector3(0.8f))], new Dictionary<string, string> { ["/World/Ground"] = "/Looks/Diffuse", ["/World/Box"] = "/Looks/Diffuse" }));
        var camera = TestScenes.Camera(new Vector3(0, 9, 0), Vector3.Zero, 40f, -Vector3.UnitZ);

        var image = TestScenes.RenderLinear(renderer, camera, 128, 128, EnvironmentPreset.Studio);
        TestScenes.SaveArtifact(image, "studio-shadow");

        var towards = Vector3.Normalize(new Vector3(-0.55f, 0.62f, 0.56f));
        var shadowed = new Vector3(0, 1, 0) - (towards / towards.Y);
        var lit = new Vector3(-shadowed.X, 0, -shadowed.Z);
        var inShadow = Sample(image, camera, shadowed);
        var inLight = Sample(image, camera, lit);

        // The shadow removes exactly the key light's Lambert term: albedo / π · E · cos θ, summed over RGB.
        var key = 0.8f / MathF.PI * 2.6f * towards.Y * (1.0f + 0.97f + 0.92f);
        Assert.Equal(key, inLight - inShadow, key * 0.12f);

        var overview = TestScenes.RenderLinear(renderer, TestScenes.Camera(new Vector3(3.5f, 3f, 5f), new Vector3(0, 0.5f, 0)), 256, 160, EnvironmentPreset.Studio, settings: TestScenes.Settings with { Exposure = -1.5 });
        TestScenes.SaveArtifact(overview, "studio-scene");
    }

    [Fact]
    public async Task InfiniteGrid_DrawsTheAxesOnTheGroundPlane()
    {
        using var renderer = new D3D12Scene3DRenderer(fixture.RequireProvider());
        renderer.SetScene(TestScenes.Snapshot());
        var request = new Scene3DOfflineRequest(TestScenes.Camera(new Vector3(0, 1, 6), new Vector3(0, 1, 0)), 96, 64, 0, TestScenes.Settings, EnvironmentPreset.Neutral, RendererBackend3D.Direct3D12Pbr, TransparentBackground: true, OutputFormat: PixelFormatKind.Rgba16Float) { ShowGrid = true };

        var image = await renderer.RenderToImageAsync(request, null, TestContext.Current.CancellationToken);
        var hidden = await renderer.RenderToImageAsync(request with { ShowGrid = false }, null, TestContext.Current.CancellationToken);
        TestScenes.SaveArtifact(image, "grid");

        var covered = 0;
        var red = 0;
        for (var y = 0; y < image.Height; y++)
        {
            for (var x = 0; x < image.Width; x++)
            {
                var p = TestScenes.Pixel(image, x, y);
                Assert.Equal(0f, TestScenes.Pixel(hidden, x, y).W);
                covered += p.W > 0.05f ? 1 : 0;
                red += p.W > 0.3f && p.X > p.Y * 2f ? 1 : 0;
            }
        }

        Assert.True(covered > 100, $"Only {covered} grid pixels.");
        Assert.True(red > 10, $"Only {red} pixels of the red X axis.");
        Assert.Equal(0f, TestScenes.Mean(image, 0, 0, 96, 30).W);
    }

    [Fact]
    public async Task ZUpStage_PutsTheGridInTheXyPlane()
    {
        using var renderer = new D3D12Scene3DRenderer(fixture.RequireProvider());
        renderer.SetScene(TestScenes.Snapshot(up: UpAxis.Z));
        var camera = TestScenes.Camera(new Vector3(0, -6, 1), new Vector3(0, 0, 1), 40f, Vector3.UnitZ);
        var request = new Scene3DOfflineRequest(camera, 96, 64, 0, TestScenes.Settings, EnvironmentPreset.Outdoor, RendererBackend3D.Direct3D12Pbr, TransparentBackground: true, OutputFormat: PixelFormatKind.Rgba16Float) { ShowGrid = true };

        var image = await renderer.RenderToImageAsync(request, null, TestContext.Current.CancellationToken);

        // Ground below the horizon (lower half), sky above; the red X axis crosses the view at y = 0.
        Assert.Equal(0f, TestScenes.Mean(image, 0, 0, 96, 30).W);
        Assert.True(TestScenes.Mean(image, 0, 34, 96, 30).W > 0.02f);
        var red = 0;
        for (var y = 32; y < 64; y++)
        {
            for (var x = 0; x < 96; x++)
            {
                var p = TestScenes.Pixel(image, x, y);
                red += p.W > 0.3f && p.X > p.Y * 2f ? 1 : 0;
            }
        }

        Assert.True(red > 10, $"Only {red} pixels of the red X axis.");
    }

    [Fact]
    public void Instances_AndInvisiblePrims_FollowTheSnapshot()
    {
        var template = TestScenes.Sphere("/World/Balls", 0.4f);
        var sphere = new SceneMesh(template.PrimPath, [.. template.Positions], [.. template.Indices], normals: template.Normals is null ? null : [.. template.Normals])
        {
            InstanceTransforms = [Matrix4x4.CreateTranslation(-1, 0, 0), Matrix4x4.CreateTranslation(1, 0, 0)],
        };
        var hidden = TestScenes.Sphere("/World/Hidden", 0.4f);
        using var renderer = new D3D12Scene3DRenderer(fixture.RequireProvider());
        renderer.SetScene(TestScenes.Snapshot([sphere, hidden], [Diffuse(new Vector3(0.8f))], new Dictionary<string, string> { ["/World/Balls"] = "/Looks/Diffuse", ["/World/Hidden"] = "/Looks/Diffuse" }, invisible: new HashSet<string> { "/World/Hidden" }));

        var image = TestScenes.RenderLinear(renderer, Front, 64, 32, transparent: true);

        var left = TestScenes.Pixel(image, 32 - 11, 16).W;
        var right = TestScenes.Pixel(image, 32 + 11, 16).W;
        Assert.Equal(1f, left, 0.01f);
        Assert.Equal(1f, right, 0.01f);
        Assert.Equal(0f, TestScenes.Pixel(image, 32, 16).W, 0.01f);
    }

    [Fact]
    public void ApplyChange_MovesTheMeshWithoutUploadingItAgain()
    {
        var sphere = TestScenes.Sphere("/World/Ball", 0.5f);
        var material = Diffuse(new Vector3(0.8f));
        using var renderer = new D3D12Scene3DRenderer(fixture.RequireProvider());
        renderer.SetScene(TestScenes.Snapshot([sphere], [material], Bind("/World/Ball")));
        var before = TestScenes.RenderLinear(renderer, Front, 64, 32, transparent: true);
        Assert.True(renderer.GpuScene!.TryGetMeshGpu(sphere, out var uploaded));

        var moved = TestScenes.Snapshot([sphere], [material], Bind("/World/Ball"), world: new Dictionary<string, Matrix4x4> { ["/World/Ball"] = Matrix4x4.CreateTranslation(1.2f, 0, 0) }, revision: 2);
        renderer.ApplyChange(new SceneChange(2, ["/World/Ball"], SceneChangeKind.Transform), moved);
        var after = TestScenes.RenderLinear(renderer, Front, 64, 32, transparent: true);

        Assert.Equal(1f, TestScenes.Pixel(before, 32, 16).W, 0.01f);
        Assert.Equal(0f, TestScenes.Pixel(after, 32, 16).W, 0.01f);
        Assert.Equal(1f, TestScenes.Pixel(after, 32 + 12, 16).W, 0.01f);
        Assert.True(renderer.GpuScene!.TryGetMeshGpu(sphere, out var reused));
        Assert.Same(uploaded, reused);
    }

    [Fact]
    public async Task OfflineRender_HonoursCancellationAndReportsProgress()
    {
        using var renderer = new D3D12Scene3DRenderer(fixture.RequireProvider());
        renderer.SetScene(TestScenes.Snapshot([TestScenes.Sphere("/World/Ball")], [Diffuse(new Vector3(0.5f))], Bind("/World/Ball")));
        var request = new Scene3DOfflineRequest(Front, 16, 16, 0, TestScenes.Settings, EnvironmentPreset.Neutral, RendererBackend3D.Direct3D12Pbr);
        var reports = new List<double>();

        var image = await renderer.RenderToImageAsync(request, new SynchronousProgress(reports), TestContext.Current.CancellationToken);

        Assert.Equal(PixelFormatKind.Bgra8Premultiplied, image.Format);
        Assert.Equal([1.0], reports);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => renderer.RenderToImageAsync(request, null, cancelled.Token));
    }

    internal static ScenePbrMaterial Diffuse(Vector3 albedo, string path = "/Looks/Diffuse")
        => new(path) { BaseColor = albedo, UseSpecularWorkflow = true, SpecularColor = Vector3.Zero, Roughness = 1f };

    internal static ScenePbrMaterial Emitter(string path, Vector3 emission, float opacity)
        => new(path) { BaseColor = Vector3.Zero, Emissive = emission, Opacity = opacity, UseSpecularWorkflow = true, SpecularColor = Vector3.Zero, Roughness = 1f };

    internal static Dictionary<string, string> Bind(string prim, string material = "/Looks/Diffuse") => new() { [prim] = material };

    private static void AssertDominant(Vector4 color, int channel, string where)
    {
        var values = new[] { color.X, color.Y, color.Z };
        for (var i = 0; i < 3; i++)
        {
            if (i != channel)
            {
                Assert.True(values[channel] > (values[i] * 3f) + 0.1f, $"{where}: {color} is not dominated by channel {channel}.");
            }
        }
    }

    private static float Sample(ImageFrameBuffer image, CameraState camera, Vector3 world)
    {
        Assert.True(camera.TryProject(world, new PreviewClone.Core.Geometry.SizeD(image.Width, image.Height), out var pixel, out _));
        var p = TestScenes.Mean(image, (int)pixel.X - 1, (int)pixel.Y - 1, 3, 3);
        return p.X + p.Y + p.Z;
    }

    private ImageFrameBuffer Render(ScenePbrMaterial material, EnvironmentPreset environment, string? artifact)
    {
        using var renderer = new D3D12Scene3DRenderer(fixture.RequireProvider());
        renderer.SetScene(TestScenes.Snapshot([TestScenes.Sphere("/World/Ball")], [material], Bind("/World/Ball", material.Path)));
        var image = TestScenes.RenderLinear(renderer, Front, 128, 128, environment);
        if (artifact is not null)
        {
            TestScenes.SaveArtifact(image, artifact);
        }

        return image;
    }

    private sealed class SynchronousProgress(List<double> reports) : IProgress<double>
    {
        public void Report(double value) => reports.Add(value);
    }
}
