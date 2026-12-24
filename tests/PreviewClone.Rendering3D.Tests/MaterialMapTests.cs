using System.Numerics;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.Scene3D;
using PreviewClone.Rendering;
using PreviewClone.Rendering3D.Tests.Raytracing;

namespace PreviewClone.Rendering3D.Tests;

/// <summary>The renderer a material or dome test runs on.</summary>
public enum TestRenderer
{
    Forward,
    Dxr,
    Cpu,
}

/// <summary>
/// Texture channels, separate scalar maps and texture factors: a scene with a map must look exactly like the same scene with
/// the map's value as a constant, in the forward renderer and both path tracers.
/// </summary>
[Collection(WarpCollection.Name)]
public sealed class MaterialMapTests(WarpFixture fixture)
{
    /// <summary>
    /// The random numbers of every DXR render in this file. With new ones each time, two renders of the very same scene differed by
    /// up to 0.038 (ten pairs, median 0.014), so a limit of 0.04 failed by chance. With the same ones they are equal, and a
    /// difference comes from the material alone.
    /// </summary>
    internal const uint Seed = 20261223;

    private static readonly ScenePbrMaterial s_base = new("/Looks/M") { BaseColor = new Vector3(0.9f, 0.5f, 0.1f), Metallic = 0f, Roughness = 0.9f };

    public static TheoryData<TestRenderer> Renderers => [TestRenderer.Forward, TestRenderer.Dxr, TestRenderer.Cpu];

    /// <summary>Different values in every channel, so that reading a wrong one shows.</summary>
    private static SceneTexture Map(string key, byte r, byte g, byte b, byte a = 255, Vector4? scale = null)
        => new(key, key + ".raw", () => TestScenes.RawImage(1, 1, [b, g, r, a]), scale: scale, sourceColorSpace: TextureColorSpace.Raw);

    [Theory]
    [MemberData(nameof(Renderers))]
    public void SeparateMaps_ReadTheirOwnTextureAndChannel(TestRenderer backend)
        => AssertSame(
            backend,
            s_base with
            {
                RoughnessTexture = Map("rough", 51, 255, 255),
                RoughnessChannel = TextureChannel.Red,
                MetallicTexture = Map("metal", 0, 0, 255, 0),
                MetallicChannel = TextureChannel.Blue,
            },
            s_base with { Metallic = 1f, Roughness = 0.2f });

    [Theory]
    [MemberData(nameof(Renderers))]
    public void RoughnessMapAlone_KeepsTheConstantMetalness(TestRenderer backend)
        => AssertSame(
            backend,
            s_base with { Metallic = 1f, RoughnessTexture = Map("rough", 255, 51, 0), RoughnessChannel = TextureChannel.Green },
            s_base with { Metallic = 1f, Roughness = 0.2f });

    [Theory]
    [MemberData(nameof(Renderers))]
    public void MetalnessMapAlone_KeepsTheConstantRoughness(TestRenderer backend)
        => AssertSame(
            backend,
            s_base with { Roughness = 0.3f, MetallicTexture = Map("metal", 255, 0, 0), MetallicChannel = TextureChannel.Red },
            s_base with { Roughness = 0.3f, Metallic = 1f });

    [Theory]
    [MemberData(nameof(Renderers))]
    public void PackedMap_IsMultipliedByTheGltfFactors(TestRenderer backend)
        => AssertSame(
            backend,
            s_base with
            {
                BaseColorTexture = Map("white", 255, 255, 255, 255, new Vector4(0.2f, 0.4f, 0.6f, 1f)),
                MetallicRoughnessTexture = Map("mr", 0, 255, 255, 255, new Vector4(1f, 0.25f, 0.5f, 1f)),
            },
            s_base with { BaseColor = new Vector3(0.2f, 0.4f, 0.6f), Roughness = 0.25f, Metallic = 0.5f });

    [Theory]
    [MemberData(nameof(Renderers))]
    public void OpacityMap_UsesTheAuthoredChannel_EvenWhenTheImageHasAlpha(TestRenderer backend)
        => AssertSame(
            backend,
            s_base with { OpacityTexture = Map("alpha", 0, 255, 255, 200), OpacityChannel = TextureChannel.Red, OpacityThreshold = 0.5f },
            s_base with { Opacity = 0f, OpacityThreshold = 0.5f });

    [Theory]
    [MemberData(nameof(Renderers))]
    public void SpecularWorkflow_UsesItsRoughnessMap(TestRenderer backend)
    {
        var specular = s_base with { UseSpecularWorkflow = true, SpecularColor = new Vector3(0.8f) };
        AssertSame(backend, specular with { RoughnessTexture = Map("rough", 51, 255, 255) }, specular with { Roughness = 0.2f });
    }

    private void AssertSame(TestRenderer backend, ScenePbrMaterial mapped, ScenePbrMaterial constant)
    {
        var withMap = Render(backend, mapped);
        var expected = Render(backend, constant);
        var withoutMap = Render(backend, s_base);

        // A wrong channel gives 0.08 or more, a roughness of 0.25 in place of 0.2 already 0.0104.
        const float Limit = 0.01f;
        Assert.True(Difference(withMap, expected) < Limit, $"{backend}: the map differs from its constant by {Difference(withMap, expected)}.");
        Assert.True(Difference(withoutMap, expected) > 0.06f, $"{backend}: the test scene does not show the map ({Difference(withoutMap, expected)}).");
    }

    private ImageFrameBuffer Render(TestRenderer backend, ScenePbrMaterial material)
    {
        var provider = fixture.RequireProvider();
        if (backend == TestRenderer.Dxr)
        {
            RtTestScenes.RequireDxr(provider);
        }

        using var renderer = new D3D12Scene3DRenderer(provider, new TestScenes.RawCodecs()) { ForceCpuPathTracer = backend == TestRenderer.Cpu, RaytraceSeed = Seed };
        renderer.SetScene(TestScenes.Snapshot([TestScenes.Sphere("/World/Ball")], [material], RtTestScenes.Bind(("/World/Ball", material.Path))));
        return backend == TestRenderer.Forward
            ? TestScenes.RenderLinear(renderer, RtTestScenes.Front, 24, 24, EnvironmentPreset.Studio)
            : RtTestScenes.Trace(renderer, RtTestScenes.Front, 24, 24, EnvironmentPreset.Studio, backend == TestRenderer.Dxr ? RaytraceQuality.Good : RaytraceQuality.Draft);
    }

    // The mean difference of 8 × 8 blocks: a map is filtered and rounded to 8 bits, so single pixels need not be equal.
    private static float Difference(ImageFrameBuffer a, ImageFrameBuffer b)
    {
        const int Block = 8;
        var sum = 0f;
        for (var y = 0; y < a.Height; y += Block)
        {
            for (var x = 0; x < a.Width; x += Block)
            {
                var d = Vector4.Abs(TestScenes.Mean(a, x, y, Block, Block) - TestScenes.Mean(b, x, y, Block, Block));
                sum += MathF.Max(d.X, MathF.Max(d.Y, d.Z));
            }
        }

        return sum * Block * Block / (a.Width * a.Height);
    }
}

/// <summary>Textured dome lights: orientation, background, lighting and the fallback, on every renderer.</summary>
[Collection(WarpCollection.Name)]
public sealed class DomeLightTests(WarpFixture fixture)
{
    // OpenEXR lat-long orientation: the image centre is +Z, a quarter further left +X, a quarter further right -X.
    private static readonly Vector3 s_front = new(1, 0, 0);
    private static readonly Vector3 s_left = new(0, 1, 0);
    private static readonly Vector3 s_right = new(0, 0, 1);

    [Theory]
    [MemberData(nameof(MaterialMapTests.Renderers), MemberType = typeof(MaterialMapTests))]
    public void Background_FollowsTheOpenExrOrientation_AndTheLightsRotation(TestRenderer backend)
    {
        var dome = new SceneLight("/World/Sky", SceneLightKind.Dome) { DomeTexture = Sky() };

        AssertColour(s_front, Look(backend, dome, Vector3.UnitZ), "+Z");
        AssertColour(s_left, Look(backend, dome, Vector3.UnitX), "+X");
        AssertColour(s_right, Look(backend, dome, -Vector3.UnitX), "-X");
        AssertColour(Vector3.One, Look(backend, dome, Vector3.UnitY), "zenith");

        // Turned 90° about Y (and moved, which a dome ignores): the image centre is now at +X.
        var turned = Matrix4x4.CreateRotationY(MathF.PI / 2f) * Matrix4x4.CreateTranslation(100, 200, 300);
        AssertColour(s_front, Look(backend, dome, Vector3.UnitX, turned), "+X after the turn");

        // Z-up stage: the pole follows the light's own axis setting.
        AssertColour(Vector3.One, Look(backend, dome with { DomePole = UpAxis.Z }, Vector3.UnitZ, up: UpAxis.Z), "+Z pole");
        AssertColour(Vector3.One, Look(backend, dome, Vector3.UnitY, up: UpAxis.Z), "+Y pole");
        AssertColour(s_front, Look(backend, dome with { DomePole = UpAxis.Z }, -Vector3.UnitY, up: UpAxis.Z), "-Y after the pole turn");
    }

    [Theory]
    [MemberData(nameof(MaterialMapTests.Renderers), MemberType = typeof(MaterialMapTests))]
    public void Surfaces_AreLitByTheSideOfTheMapTheyFace(TestRenderer backend)
    {
        var dome = new SceneLight("/World/Sky", SceneLightKind.Dome) { DomeTexture = Sky(), Intensity = 2f };
        var facingFront = Card(backend, [dome], Matrix4x4.Identity, Vector3.UnitZ);
        var facingLeft = Card(backend, [dome], Matrix4x4.CreateRotationY(MathF.PI / 2f), Vector3.UnitX);

        Assert.True(facingFront.X > 1.5f * facingFront.Y && facingFront.X > 1.5f * facingFront.Z, $"{backend} front: {facingFront}");
        Assert.True(facingLeft.Y > 1.5f * facingLeft.X && facingLeft.Y > 1.5f * facingLeft.Z, $"{backend} left: {facingLeft}");
    }

    [Theory]
    [MemberData(nameof(MaterialMapTests.Renderers), MemberType = typeof(MaterialMapTests))]
    public void WhiteMap_EqualsAnUntexturedDome_AndSoDoesAMapThatCannotBeDecoded(TestRenderer backend)
    {
        var plain = new SceneLight("/World/Sky", SceneLightKind.Dome) { Intensity = 0.8f, Color = new Vector3(1f, 0.5f, 0.25f) };
        var white = plain with { DomeTexture = TestScenes.RawTexture("white", 8, 4, [.. Enumerable.Repeat((byte)255, 8 * 4 * 4)]) };

        var expected = Card(backend, [plain], Matrix4x4.Identity, Vector3.UnitZ);
        var textured = Card(backend, [white], Matrix4x4.Identity, Vector3.UnitZ);
        var broken = Card(backend, [plain with { DomeTexture = new SceneTexture("broken", "broken.hdr", () => throw new FileNotFoundException()) }], Matrix4x4.Identity, Vector3.UnitZ);

        Assert.InRange(expected.X, 0.6f, 0.9f);
        Assert.True(Vector4.Distance(expected, textured) < 0.03f, $"{backend}: {textured} instead of {expected}");
        Assert.True(Vector4.Distance(expected, broken) < 0.03f, $"{backend}: {broken} instead of {expected}");
    }

    [Fact]
    public void RemovingTheDome_RestoresThePreset()
    {
        using var renderer = Renderer(TestRenderer.Forward);
        renderer.SetScene(TestScenes.Snapshot(lights: [new SceneLight("/World/Sky", SceneLightKind.Dome) { DomeTexture = Sky() }]));
        var lit = Centre(TestRenderer.Forward, renderer, Vector3.Zero, Vector3.UnitZ, Vector3.UnitY);
        renderer.SetScene(TestScenes.Snapshot(revision: 2));
        var dark = Centre(TestRenderer.Forward, renderer, Vector3.Zero, Vector3.UnitZ, Vector3.UnitY);

        AssertColour(s_front, lit, "with the dome");
        Assert.True(dark.X < 0.1f, $"{dark}");
    }

    private Vector4 Look(TestRenderer backend, SceneLight dome, Vector3 direction, Matrix4x4? world = null, UpAxis up = UpAxis.Y)
    {
        using var renderer = Renderer(backend);
        renderer.SetScene(TestScenes.Snapshot(lights: [dome], world: new Dictionary<string, Matrix4x4> { [dome.Path] = world ?? Matrix4x4.Identity }, up: up));
        var stageUp = up == UpAxis.Z ? Vector3.UnitZ : Vector3.UnitY;
        return Centre(backend, renderer, Vector3.Zero, direction, MathF.Abs(Vector3.Dot(stageUp, direction)) > 0.9f ? Vector3.UnitX : stageUp);
    }

    private Vector4 Card(TestRenderer backend, SceneLight[] lights, Matrix4x4 cardWorld, Vector3 facing)
    {
        using var renderer = Renderer(backend);
        renderer.SetScene(TestScenes.Snapshot(
            [TestScenes.Quad("/World/Card", 3f)],
            [RtTestScenes.Diffuse("/Looks/White", Vector3.One) with { UseSpecularWorkflow = true, SpecularColor = Vector3.Zero }],
            RtTestScenes.Bind(("/World/Card", "/Looks/White")),
            lights,
            world: new Dictionary<string, Matrix4x4> { ["/World/Card"] = cardWorld }));
        return Centre(backend, renderer, facing * 4f, -facing, Vector3.UnitY);
    }

    private D3D12Scene3DRenderer Renderer(TestRenderer backend)
    {
        var provider = fixture.RequireProvider();
        if (backend == TestRenderer.Dxr)
        {
            RtTestScenes.RequireDxr(provider);
        }

        return new D3D12Scene3DRenderer(provider, new TestScenes.RawCodecs()) { ForceCpuPathTracer = backend == TestRenderer.Cpu, RaytraceSeed = MaterialMapTests.Seed };
    }

    private static Vector4 Centre(TestRenderer backend, D3D12Scene3DRenderer renderer, Vector3 eye, Vector3 direction, Vector3 up)
    {
        var camera = TestScenes.Camera(eye, eye + (direction * 2f), up: up);
        var image = backend == TestRenderer.Forward
            ? TestScenes.RenderLinear(renderer, camera, 24, 24, EnvironmentPreset.StageLights)
            : RtTestScenes.Trace(renderer, camera, 24, 24, EnvironmentPreset.StageLights);
        return TestScenes.Mean(image, 10, 10, 4, 4);
    }

    private static void AssertColour(Vector3 expected, Vector4 actual, string what)
        => Assert.True(Vector3.Distance(expected, new Vector3(actual.X, actual.Y, actual.Z)) < 0.12f, $"{what}: {actual} instead of {expected}");

    /// <summary>Red around the image centre, green a quarter to the left, blue a quarter to the right, dark at the seam; white polar cap, black nadir.</summary>
    private static SceneTexture Sky()
    {
        const int Width = 64;
        const int Height = 32;
        var pixels = new byte[Width * Height * 4];
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                var o = ((y * Width) + x) * 4;
                pixels[o + 3] = 255;
                if (y < 6)
                {
                    pixels[o] = pixels[o + 1] = pixels[o + 2] = 255;
                }
                else if (y < 26)
                {
                    var channel = x switch { >= 8 and < 24 => 1, >= 24 and < 40 => 2, >= 40 and < 56 => 0, _ => -1 };
                    if (channel >= 0)
                    {
                        pixels[o + channel] = 255;
                    }
                }
            }
        }

        return TestScenes.RawTexture("sky", Width, Height, pixels);
    }
}
