using System.Numerics;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.Scene3D;
using PreviewClone.Rendering;
using PreviewClone.Rendering3D.Raytracing;

namespace PreviewClone.Rendering3D.Tests.Raytracing;

/// <summary>DXR 1.1 path tracer and managed CPU tracer on WARP (M4-DESIGN §5 raytracer tests).</summary>
[Collection(WarpCollection.Name)]
public sealed class PathTracerRenderTests(WarpFixture fixture)
{
    [Fact]
    public void DxrFurnace_WhiteDiffuseSphereInAWhiteEnvironment_IsOne()
    {
        var provider = fixture.RequireProvider();
        RtTestScenes.RequireDxr(provider);
        using var renderer = FurnaceRenderer(provider);

        var image = RtTestScenes.Trace(renderer, RtTestScenes.Front, 32, 32, EnvironmentPreset.Neutral, RaytraceQuality.Good);
        RtTestScenes.Save(image, "dxr-furnace");

        var mean = TestScenes.Mean(image, 12, 12, 8, 8);
        Assert.InRange(mean.X, 0.98f, 1.02f);
        Assert.InRange(mean.Y, 0.98f, 1.02f);
        Assert.InRange(mean.Z, 0.98f, 1.02f);
        Assert.Equal(0.42f, TestScenes.Pixel(image, 1, 1).X, 0.01f);
    }

    [Fact]
    public void CpuFurnace_WhiteDiffuseSphereInAWhiteEnvironment_IsOne()
    {
        using var renderer = FurnaceRenderer(fixture.RequireProvider());
        renderer.ForceCpuPathTracer = true;

        var image = RtTestScenes.Trace(renderer, RtTestScenes.Front, 32, 32, EnvironmentPreset.Neutral, RaytraceQuality.Good);

        var mean = TestScenes.Mean(image, 12, 12, 8, 8);
        Assert.InRange(mean.X, 0.98f, 1.02f);
        Assert.InRange(mean.Y, 0.98f, 1.02f);
        Assert.InRange(mean.Z, 0.98f, 1.02f);
    }

    [Fact]
    public void GlassSphere_RefractsTheEnvironmentUpsideDown_WhileIor1IsInvisible()
    {
        var provider = fixture.RequireProvider();
        RtTestScenes.RequireDxr(provider);
        var glass = Render(provider, new ScenePbrMaterial("/Looks/Glass") { BaseColor = Vector3.One, Opacity = 0f, Ior = 1.5f, Roughness = 0f }, "dxr-glass-sphere");
        var clear = Render(provider, new ScenePbrMaterial("/Looks/Clear") { BaseColor = Vector3.One, Opacity = 0f, Ior = 1f, Roughness = 0f }, null);

        // Without refraction the sphere is invisible: sky above the horizon, ground below.
        var clearTop = RtTestScenes.Luminance(clear, 28, 22, 8, 4);
        var clearBottom = RtTestScenes.Luminance(clear, 28, 38, 8, 4);
        Assert.True(clearTop > clearBottom * 1.5f, $"ior 1: top {clearTop} vs bottom {clearBottom}");

        // A glass ball is a lens: it shows the environment behind it inverted (ground at the top, sky at the bottom).
        var glassTop = RtTestScenes.Luminance(glass, 28, 22, 8, 4);
        var glassBottom = RtTestScenes.Luminance(glass, 28, 38, 8, 4);
        Assert.True(glassBottom > glassTop * 1.5f, $"glass: top {glassTop} vs bottom {glassBottom}");
        Assert.True(glassTop > 0.02f);

        static ImageFrameBuffer Render(D3D12DeviceProvider provider, ScenePbrMaterial material, string? artifact)
        {
            using var renderer = new D3D12Scene3DRenderer(provider);
            renderer.SetScene(TestScenes.Snapshot([TestScenes.Sphere("/World/Ball", 1f, 64, 48)], [material], RtTestScenes.Bind(("/World/Ball", material.Path))));
            var image = RtTestScenes.Trace(renderer, TestScenes.Camera(new Vector3(0, 0, 3.2f), Vector3.Zero), 64, 64, EnvironmentPreset.Outdoor, RaytraceQuality.Draft);
            if (artifact is not null)
            {
                RtTestScenes.Save(image, artifact);
            }

            return image;
        }
    }

    [Fact]
    public void CpuTracer_MatchesDxr_WithinTheMeanErrorBudget()
    {
        var provider = fixture.RequireProvider();
        RtTestScenes.RequireDxr(provider);
        using var renderer = new D3D12Scene3DRenderer(provider);
        renderer.SetScene(ComparisonScene());
        var camera = TestScenes.Camera(new Vector3(0, 1.6f, 4.5f), new Vector3(0, 0.5f, 0));

        var dxr = RtTestScenes.Trace(renderer, camera, 48, 36, EnvironmentPreset.Studio, RaytraceQuality.Good);
        renderer.ForceCpuPathTracer = true;
        var cpu = RtTestScenes.Trace(renderer, camera, 48, 36, EnvironmentPreset.Studio, RaytraceQuality.Good);
        RtTestScenes.Save(dxr, "compare-dxr");
        RtTestScenes.Save(cpu, "compare-cpu");

        // Per 6×6-block means (pixel noise averages out) and the image mean.
        var blockError = 0f;
        var blocks = 0;
        for (var by = 0; by < 36; by += 6)
        {
            for (var bx = 0; bx < 48; bx += 6)
            {
                blockError += MathF.Abs(RtTestScenes.Luminance(dxr, bx, by, 6, 6) - RtTestScenes.Luminance(cpu, bx, by, 6, 6));
                blocks++;
            }
        }

        var meanDxr = RtTestScenes.Luminance(dxr, 0, 0, 48, 36);
        var meanCpu = RtTestScenes.Luminance(cpu, 0, 0, 48, 36);
        Assert.True(blockError / blocks < 0.03f * MathF.Max(meanDxr, 0.1f) + 0.01f, $"block MAE {blockError / blocks}, mean {meanDxr}");
        Assert.Equal(meanDxr, meanCpu, 0.02f * meanDxr);
    }

    [Fact]
    public void ShadowDistance_LimitsShadowRaysOnlyForTheRaytracerWithPhotorealOff()
    {
        var provider = fixture.RequireProvider();
        RtTestScenes.RequireDxr(provider);
        using var renderer = new D3D12Scene3DRenderer(provider);
        var sun = new SceneLight("/World/Sun", SceneLightKind.Distant) { Intensity = MathF.PI, Normalize = true };
        var white = RtTestScenes.Diffuse("/Looks/White", new Vector3(0.8f));
        renderer.SetScene(TestScenes.Snapshot(
            [RtTestScenes.Ground("/World/Ground", 3f), TestScenes.Box("/World/Blocker", new Vector3(0, 1f, 0), new Vector3(0.3f))],
            [white],
            RtTestScenes.Bind(("/World/Ground", "/Looks/White"), ("/World/Blocker", "/Looks/White")),
            [sun],
            world: new Dictionary<string, Matrix4x4> { ["/World/Sun"] = Matrix4x4.CreateRotationX(-MathF.PI / 2f) }));
        var camera = TestScenes.Camera(new Vector3(0, 4f, 3f), Vector3.Zero);
        Assert.True(camera.TryProject(Vector3.Zero, new SizeD(32, 32), out var origin, out _));
        var (px, py) = ((int)origin.X - 1, (int)origin.Y - 1);

        float Shade(Viewport3DSettings settings)
        {
            var image = RtTestScenes.Trace(renderer, camera, 32, 32, EnvironmentPreset.StageLights, RaytraceQuality.Draft, settings);
            return TestScenes.Mean(image, px, py, 3, 3).X;
        }

        var limited = Shade(new Viewport3DSettings(0, 2.2, false, 0.5));
        var unlimited = Shade(new Viewport3DSettings(0, 2.2, false, 5.0));
        renderer.PhotorealEnvironment = EnvironmentPreset.StageLights;    // same lighting, so only Shadow Distance differs
        var photoreal = Shade(new Viewport3DSettings(0, 2.2, true, 0.5));

        Assert.True(limited > 0.6f, $"short shadow range: {limited}");
        Assert.True(unlimited < 0.15f, $"long shadow range: {unlimited}");
        Assert.True(photoreal < 0.2f, $"Photoreal ignores Shadow Distance: {photoreal}");
    }

    [Fact]
    public void Volume_DeltaTracking_MatchesBeerLambert_OnDxrAndCpu()
    {
        // A purely absorbing [−1, 1]³ cube of extinction 0.5 in front of the Neutral background (0.42): T = e^(−0.5·2).
        var provider = fixture.RequireProvider();
        using var renderer = new D3D12Scene3DRenderer(provider);
        var density = Enumerable.Repeat(1f, 8 * 8 * 8).ToArray();
        var cube = new SceneVolume("/World/Fog", new VolumeDimensions(8, 8, 8), density, Matrix4x4.CreateScale(0.25f) * Matrix4x4.CreateTranslation(-1, -1, -1), null, new VolumeMaterial(0.5f, Vector3.Zero, Vector3.Zero));
        renderer.SetScene(TestScenes.Snapshot(volumes: [cube]));
        var expected = 0.42f * MathF.Exp(-1f);

        renderer.ForceCpuPathTracer = true;
        var cpu = RtTestScenes.Trace(renderer, RtTestScenes.Front, 32, 32, EnvironmentPreset.Neutral, RaytraceQuality.Good);
        Assert.Equal(expected, TestScenes.Mean(cpu, 14, 14, 4, 4).X, 0.012f);

        if (RaytracingSupport.UnavailableReason(provider) is null)
        {
            renderer.ForceCpuPathTracer = false;
            var dxr = RtTestScenes.Trace(renderer, RtTestScenes.Front, 32, 32, EnvironmentPreset.Neutral, RaytraceQuality.Good);
            RtTestScenes.Save(dxr, "dxr-volume-beer-lambert");
            Assert.Equal(expected, TestScenes.Mean(dxr, 14, 14, 4, 4).X, 0.012f);
        }
    }

    [Fact]
    public void Cutout_HolesAreSkippedByCameraAndShadowRays()
    {
        var provider = fixture.RequireProvider();
        RtTestScenes.RequireDxr(provider);
        using var renderer = new D3D12Scene3DRenderer(provider);
        var holes = new ScenePbrMaterial("/Looks/Holes") { BaseColor = new Vector3(1, 0, 0), Opacity = 0.2f, OpacityThreshold = 0.5f };
        var solid = new ScenePbrMaterial("/Looks/Solid") { BaseColor = new Vector3(1, 0, 0), Opacity = 1f, OpacityThreshold = 0.5f };
        renderer.SetScene(TestScenes.Snapshot([TestScenes.Quad("/World/A", 0.5f, offset: new Vector3(-0.8f, 0, 0)), TestScenes.Quad("/World/B", 0.5f, offset: new Vector3(0.8f, 0, 0))], [holes, solid], RtTestScenes.Bind(("/World/A", "/Looks/Holes"), ("/World/B", "/Looks/Solid"))));

        var image = RtTestScenes.Trace(renderer, RtTestScenes.Front, 64, 32, EnvironmentPreset.Neutral, RaytraceQuality.Draft);

        var hole = TestScenes.Mean(image, 17, 14, 4, 4);
        var red = TestScenes.Mean(image, 43, 14, 4, 4);
        Assert.Equal(0.42f, hole.X, 0.01f);
        Assert.Equal(0.42f, hole.Y, 0.01f);
        // Opaque red (diffuse plus the white specular highlight of the key light), not the grey environment behind it.
        Assert.True(red.X > 0.5f && red.Y < 0.25f * red.X && red.Z < 0.25f * red.X, $"solid cutout: {red}");
    }

    [Fact]
    public void Interactive_AccumulatesProgressively_AndRestartsWhenTheCameraMoves()
    {
        var provider = fixture.RequireProvider();
        RtTestScenes.RequireDxr(provider);
        using var renderer = FurnaceRenderer(provider);
        using var canvas = Canvas(provider, renderer);
        var redraws = 0;
        renderer.CanvasContent.RedrawRequested += (_, _) => Interlocked.Increment(ref redraws);

        renderer.Render(Request(RendererBackend3D.Raytracer, RtTestScenes.Front));
        for (var i = 0; i < 3; i++)
        {
            canvas.ReadbackCanvas();
        }

        var target = renderer.GpuScene!.Tracer.Target(32, 32, offline: false);
        Assert.Equal(3, target.Samples);
        Assert.False(renderer.GpuScene.PathTraceConverged);

        renderer.Render(Request(RendererBackend3D.Raytracer, TestScenes.Camera(new Vector3(0.2f, 0, 4), Vector3.Zero)));
        var image = canvas.ReadbackCanvas();
        Assert.Equal(1, target.Samples);
        Assert.True(TestScenes.Mean(image, 14, 14, 4, 4).X > 0.5f);

        renderer.Render(Request(RendererBackend3D.Raytracer, RtTestScenes.Front) with { Progressive = false });
        canvas.ReadbackCanvas();
        canvas.ReadbackCanvas();
        Assert.Equal(1, target.Samples);
        Assert.True(Volatile.Read(ref redraws) > 0);
    }

    [Fact]
    public void Photoreal_TracesWithTheDefaultEnvironment_WhateverRendererIsSelected()
    {
        var provider = fixture.RequireProvider();
        RtTestScenes.RequireDxr(provider);
        using var renderer = FurnaceRenderer(provider);
        using var canvas = Canvas(provider, renderer);

        var photoreal = new Viewport3DSettings(0, 2.2, true, 1.0);
        renderer.Render(Request(RendererBackend3D.Direct3D12Pbr, RtTestScenes.Front, EnvironmentPreset.StageLights) with { Settings = photoreal });
        var image = canvas.ReadbackCanvas();

        Assert.Equal(1, renderer.GpuScene!.Tracer.Target(32, 32, offline: false).Samples);
        Assert.True(TestScenes.Pixel(image, 1, 1).X > 0.15f, "the Studio background, not the dark StageLights one");
        var options = PathTraceOptions.Interactive(photoreal, progressive: true);
        Assert.Equal(RaytraceQualitySettings.For(RaytraceQuality.Best).MaxBounces, options.MaxBounces);
        Assert.Equal(PathTraceOptions.PhotorealSamples, options.TargetSamples);
        Assert.True(options.ShadowDistance < 0f);
    }

    [Fact]
    public void Export_UsesTheQualityPresetSamples_AndCompositesSplatsOverTheTracedImage()
    {
        var provider = fixture.RequireProvider();
        RtTestScenes.RequireDxr(provider);
        using var renderer = new D3D12Scene3DRenderer(provider);
        var dc = (1f - 0.5f) / SplatMath.ShC0;
        var off = (0f - 0.5f) / SplatMath.ShC0;
        var splat = new SceneSplatCloud("/World/Splat", [new Vector3(0, 0, 1.5f)], [new Vector3(0.15f)], [Quaternion.Identity], [1f], 0, [dc, off, off]);
        var grey = RtTestScenes.Diffuse("/Looks/Grey", new Vector3(0.5f));
        renderer.SetScene(TestScenes.Snapshot([TestScenes.Sphere("/World/Ball")], [grey], RtTestScenes.Bind(("/World/Ball", "/Looks/Grey")), splats: [splat]));
        var reports = new List<double>();
        var progress = new SyncProgress(reports);

        var image = RtTestScenes.Trace(renderer, RtTestScenes.Front, 32, 32, EnvironmentPreset.Neutral, RaytraceQuality.Draft, progress: progress);
        RtTestScenes.Save(image, "dxr-splat-composite");

        Assert.Equal(RaytraceQualitySettings.For(RaytraceQuality.Draft).SamplesPerPixel, renderer.GpuScene!.Tracer.Target(32, 32, offline: true).Samples);
        Assert.NotEmpty(reports);
        Assert.Equal(1.0, reports[^1], 3);
        var centre = TestScenes.Pixel(image, 16, 16);
        Assert.True(centre.X > 0.6f && centre.Y < 0.2f, $"splat in front of the sphere: {centre}");
        var sphere = TestScenes.Mean(image, 16, 8, 2, 2);
        Assert.True(sphere.X is > 0.3f and < 0.7f && MathF.Abs(sphere.X - sphere.Y) < 0.08f, $"grey sphere around the splat: {sphere}");
    }

    [Fact]
    public void Availability_ReportsTheRaytracerByDxrSupport_OnRendererAndFactory()
    {
        var provider = fixture.RequireProvider();
        using var renderer = new D3D12Scene3DRenderer(provider);
        var factory = new D3D12Scene3DRendererFactory(provider);
        var expected = RaytracingSupport.UnavailableReason(provider);

        Assert.Equal(expected is null, renderer.IsAvailable(RendererBackend3D.Raytracer, out var reason));
        Assert.Equal(expected, reason);
        Assert.Equal(expected is null, factory.IsAvailable(RendererBackend3D.Raytracer, out var factoryReason));
        Assert.Equal(expected, factoryReason);
        using var created = factory.Create(RendererBackend3D.Raytracer);
        Assert.Equal(expected is null ? RendererBackend3D.Raytracer : RendererBackend3D.Direct3D12Pbr, created.Backend);
    }

    internal static D3D12Scene3DRenderer FurnaceRenderer(D3D12DeviceProvider provider)
    {
        var renderer = new D3D12Scene3DRenderer(provider);
        var white = RtTestScenes.Diffuse("/Looks/White", Vector3.One);
        renderer.SetScene(TestScenes.Snapshot([TestScenes.Sphere("/World/Ball")], [white], RtTestScenes.Bind(("/World/Ball", "/Looks/White"))));
        return renderer;
    }

    internal static SceneSnapshot ComparisonScene()
    {
        var floor = RtTestScenes.Diffuse("/Looks/Floor", new Vector3(0.7f, 0.65f, 0.6f));
        var red = new ScenePbrMaterial("/Looks/Red") { BaseColor = new Vector3(0.8f, 0.15f, 0.1f), Roughness = 0.4f };
        var gold = new ScenePbrMaterial("/Looks/Gold") { BaseColor = new Vector3(1.0f, 0.78f, 0.34f), Metallic = 1f, Roughness = 0.3f };
        var panel = new SceneLight("/World/Panel", SceneLightKind.Rect) { Intensity = 6f, Width = 1.5f, Height = 1.5f };
        return TestScenes.Snapshot(
            [RtTestScenes.Ground("/World/Floor", 4f), TestScenes.Sphere("/World/Red", 0.5f, 32, 24), TestScenes.Sphere("/World/Gold", 0.5f, 32, 24)],
            [floor, red, gold],
            RtTestScenes.Bind(("/World/Floor", "/Looks/Floor"), ("/World/Red", "/Looks/Red"), ("/World/Gold", "/Looks/Gold")),
            [panel],
            world: new Dictionary<string, Matrix4x4>
            {
                ["/World/Red"] = Matrix4x4.CreateTranslation(-0.65f, 0.5f, 0),
                ["/World/Gold"] = Matrix4x4.CreateTranslation(0.65f, 0.5f, 0),
                ["/World/Panel"] = Matrix4x4.CreateRotationX(-MathF.PI / 2f) * Matrix4x4.CreateTranslation(0, 2.5f, 0.5f),
            });
    }

    private static Scene3DFrameRequest Request(RendererBackend3D backend, CameraState camera, EnvironmentPreset environment = EnvironmentPreset.Neutral)
        => new(camera, new SizeD(32, 32), 0, Viewport3DSettings.Default, environment, backend, []) { ShowGrid = false };

    private static D3D12CanvasRenderer Canvas(D3D12DeviceProvider provider, D3D12Scene3DRenderer renderer)
    {
        var canvas = new D3D12CanvasRenderer(provider, new D3D12CanvasRendererOptions
        {
            OutputMode = CanvasOutputMode.ScRgbFp16,
            PresentSyncInterval = 0,
            InitialBackdropColor = new ColorRgba(0, 0, 0, 255),
        });
        canvas.Resize(32, 32, 1f, 1f);
        canvas.SetScene(new CanvasScene([], new ViewportTransform()));
        canvas.SetContent(renderer.CanvasContent);
        return canvas;
    }

    private sealed class SyncProgress(List<double> reports) : IProgress<double>
    {
        public void Report(double value)
        {
            lock (reports)
            {
                reports.Add(value);
            }
        }
    }
}
