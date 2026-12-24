using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Scene3D;
using PreviewClone.Rendering;
using PreviewClone.Rendering3D.Internal;
using Vortice.Direct3D12;

namespace PreviewClone.Rendering3D.Tests;

/// <summary>
/// Interactive frames drawn into the shared FP16 canvas (selection outline, gizmo overlay, OpenUSD Storm external frames),
/// backend availability, DI registration and the CPU output conversions.
/// </summary>
[Collection(WarpCollection.Name)]
public sealed class CanvasAndBackendTests(WarpFixture fixture)
{
    private static readonly Vector4 Accent = new(0f, 0.188f, 0.680f, 1f);

    [Fact]
    public void SelectionOutline_DrawsTheAccentJustOutsideTheSelectedPrim()
    {
        using var renderer = SphereRenderer();
        using var canvas = Canvas(renderer);

        renderer.Render(VolumeAndPickingTests.Request(["/World/Ball"]));
        var selected = canvas.ReadbackCanvas();
        renderer.Render(VolumeAndPickingTests.Request());
        var plain = canvas.ReadbackCanvas();
        TestScenes.SaveArtifact(selected, "canvas-selection-outline");

        // The unit sphere's silhouette is 22 px from the centre of the 64² viewport.
        var outlined = 0;
        for (var x = 52; x <= 58; x++)
        {
            outlined += Vector4.Distance(Pixel(selected, x, 32), Accent) < 0.02f ? 1 : 0;
            Assert.True(Vector4.Distance(Pixel(plain, x, 32), Accent) > 0.2f);
        }

        Assert.InRange(outlined, 1, 3);
        Assert.Equal(Pixel(plain, 32, 32), Pixel(selected, 32, 32));
        Assert.Equal(Pixel(plain, 2, 2), Pixel(selected, 2, 2));
    }

    [Fact]
    public void ScatteringVolume_IsVisibleInInteractiveCanvasFrames()
    {
        // The App's conditions: an interactive canvas frame of a static stage (time code NaN = Default), Studio lighting
        // (key light on), grid on, an opaque sky and a non-emissive scattering volume (the default VDB material).
        var density = Enumerable.Repeat(1f, 16 * 16 * 16).ToArray();
        var fog = new SceneVolume("/World/Fog", new VolumeDimensions(16, 16, 16), density, Matrix4x4.CreateScale(1f / 8f) * Matrix4x4.CreateTranslation(-1, -1, -1), null,
            new VolumeMaterial(1f, new Vector3(0.8f), Vector3.Zero));
        using var renderer = new D3D12Scene3DRenderer(fixture.RequireProvider());
        using var canvas = Canvas(renderer);
        var request = VolumeAndPickingTests.Request(environment: EnvironmentPreset.Studio) with { ShowGrid = true, TimeCode = double.NaN };

        renderer.SetScene(TestScenes.Snapshot());
        renderer.Render(request);
        var empty = canvas.ReadbackCanvas();
        renderer.SetScene(TestScenes.Snapshot(volumes: [fog]));
        renderer.Render(request);
        var foggy = canvas.ReadbackCanvas();
        TestScenes.SaveArtifact(foggy, "canvas-volume-studio");

        Assert.True(Vector4.Distance(Pixel(empty, 32, 32), Pixel(foggy, 32, 32)) > 0.05f, $"The volume is invisible: {Pixel(empty, 32, 32)} vs {Pixel(foggy, 32, 32)}.");
        Assert.Equal(Pixel(empty, 1, 1), Pixel(foggy, 1, 1));
    }

    [Fact]
    public void SmokeBall_IsVisibleOnAStaticStage()
    {
        // Regression: a static stage renders at time code NaN (Default); the volume jitter seed was NaN % 97, so every
        // sample position was NaN and a smooth (zero-bordered) VDB ball drew nothing in Direct3D 12 PBR.
        const int n = 64;
        var density = new float[n * n * n];
        var center = new Vector3(n / 2f, n / 2.2f, n / 2f);
        for (var z = 0; z < n; z++)
        {
            for (var y = 0; y < n; y++)
            {
                for (var x = 0; x < n; x++)
                {
                    var r = Vector3.Distance(new Vector3(x, y, z), center) / (n * 0.42f);
                    density[(((z * n) + y) * n) + x] = MathF.Min(1f, MathF.Max(0f, 1f - r) * 2.2f);
                }
            }
        }

        var fog = new SceneVolume("/Volume", new VolumeDimensions(n, n, n), density, Matrix4x4.CreateScale(0.04f) * Matrix4x4.CreateTranslation(-1.28f, 0.1f, -1.28f), null,
            new VolumeMaterial(1f, new Vector3(0.8f), Vector3.Zero));
        using var renderer = new D3D12Scene3DRenderer(fixture.RequireProvider());
        using var canvas = new D3D12CanvasRenderer(fixture.RequireProvider(), new D3D12CanvasRendererOptions { OutputMode = CanvasOutputMode.ScRgbFp16, PresentSyncInterval = 0, InitialBackdropColor = new ColorRgba(0, 0, 0, 255) });
        canvas.Resize(256, 160, 1f, 1f);
        canvas.SetScene(new CanvasScene([], new ViewportTransform()));
        canvas.SetContent(renderer.CanvasContent);
        var camera = new CameraState(new Vector3(3.318f, 3.643f, 4.751f), new Vector3(0.02f, 1.32f, 0.04f), Vector3.UnitY, 0.698f, 0.01f, 100f);
        var request = new Scene3DFrameRequest(camera, new PreviewClone.Core.Geometry.SizeD(256, 160), double.NaN, TestScenes.Settings, EnvironmentPreset.Studio, RendererBackend3D.Direct3D12Pbr, [], null);
        renderer.SetScene(TestScenes.Snapshot());
        renderer.Render(request);
        var empty = canvas.ReadbackCanvas();
        renderer.SetScene(TestScenes.Snapshot(volumes: [fog]));
        renderer.Render(request);
        var foggy = canvas.ReadbackCanvas();
        TestScenes.SaveArtifact(foggy, "canvas-smoke-static-stage");
        canvas.SetContent(null);
        Assert.True(Vector4.Distance(Pixel(empty, 128, 80), Pixel(foggy, 128, 80)) > 0.05f, $"The smoke ball is invisible: {Pixel(empty, 128, 80)} vs {Pixel(foggy, 128, 80)}.");
    }

    [Fact]
    public void GizmoOverlay_DrawsTheTranslateAxesFromThePivot()
    {
        using var renderer = SphereRenderer();
        using var canvas = Canvas(renderer);
        var gizmo = new GizmoOverlay(TransformGizmoMode.Translate, Vector3.Zero, Matrix4x4.Identity, GizmoLayout.Default);

        renderer.Render(VolumeAndPickingTests.Request(gizmo: gizmo));
        var image = canvas.ReadbackCanvas();
        TestScenes.SaveArtifact(image, "canvas-gizmo");

        // +X runs right of the pivot (red), +Y up (green); the axes are drawn over the sphere.
        Assert.True(CountNear(image, GizmoMesh.ColorX, 33, 63, 26, 38) > 4, "The red X handle is missing.");
        Assert.True(CountNear(image, GizmoMesh.ColorY, 26, 38, 0, 31) > 4, "The green Y handle is missing.");
        Assert.Equal(0, CountNear(image, GizmoMesh.ColorX, 0, 25, 0, 63));
    }

    [Fact]
    public async Task StormBackend_ShowsTheExternalFrame_WithOurOverlaysOnTop()
    {
        using var renderer = SphereRenderer();
        Assert.False(renderer.IsAvailable(RendererBackend3D.OpenUsdStorm, out var reason));
        Assert.False(string.IsNullOrEmpty(reason));
        var requests = new List<ExternalFrameRequest>();
        renderer.SetExternalFrameProvider((request, _) =>
        {
            lock (requests)
            {
                requests.Add(request);
            }

            return Task.FromResult<ExternalFrame?>(Solid(request.Width, request.Height, new Vector4(0.2f, 0.4f, 0.6f, 1f)));
        });
        Assert.True(renderer.IsAvailable(RendererBackend3D.OpenUsdStorm, out reason));
        Assert.Null(reason);

        var offline = await renderer.RenderToImageAsync(
            new Scene3DOfflineRequest(VolumeAndPickingTests.Request().Camera, 40, 30, 0, TestScenes.Settings, EnvironmentPreset.Neutral, RendererBackend3D.OpenUsdStorm, OutputFormat: PixelFormatKind.Rgba16Float),
            null,
            TestContext.Current.CancellationToken);
        Assert.Equal(new Vector4(0.2f, 0.4f, 0.6f, 1f), TestScenes.Pixel(offline, 20, 15), new ToleranceComparer(2e-3f));
        Assert.Contains(requests, r => r is { Width: 40, Height: 30 });

        // Interactive: the frame arrives asynchronously; the selection outline comes from our own ID pass.
        using var canvas = Canvas(renderer);
        var image = canvas.ReadbackCanvas();
        for (var attempt = 0; attempt < 50 && Vector4.Distance(Pixel(image, 32, 32), new Vector4(0.2f, 0.4f, 0.6f, 1f)) > 2e-3f; attempt++)
        {
            renderer.Render(VolumeAndPickingTests.Request(["/World/Ball"], backend: RendererBackend3D.OpenUsdStorm));
            await Task.Delay(40, TestContext.Current.CancellationToken);
            image = canvas.ReadbackCanvas();
        }

        Assert.Equal(new Vector4(0.2f, 0.4f, 0.6f, 1f), Pixel(image, 32, 32), new ToleranceComparer(2e-3f));
        Assert.True(Enumerable.Range(52, 7).Any(x => Vector4.Distance(Pixel(image, x, 32), Accent) < 0.02f), "No outline over the Storm frame.");
        Assert.Equal(RendererBackend3D.OpenUsdStorm, renderer.Backend);
    }

    [Fact]
    public async Task StormBackend_GroundCoplanarWithTheGrid_HidesTheGrid()
    {
        // The App draws the grid over Storm frames depth-tested against our own depth-only meshes: a floor whose top face
        // lies on the grid plane must hide the grid exactly as in the PBR renderer.
        using var renderer = new D3D12Scene3DRenderer(fixture.RequireProvider());
        renderer.SetScene(TestScenes.Snapshot([TestScenes.Box("/World/Floor", new Vector3(0, -0.05f, 0), new Vector3(4f, 0.05f, 4f))], [PbrRenderTests.Diffuse(new Vector3(0.5f))], PbrRenderTests.Bind("/World/Floor")));
        var solid = new Vector4(0.2f, 0.4f, 0.6f, 1f);
        renderer.SetExternalFrameProvider((request, _) => Task.FromResult<ExternalFrame?>(Solid(request.Width, request.Height, solid)));
        using var canvas = Canvas(renderer);
        var request = VolumeAndPickingTests.Request(backend: RendererBackend3D.OpenUsdStorm) with { Camera = TestScenes.Camera(new Vector3(0, 2.5f, 3.5f), Vector3.Zero), ShowGrid = true };
        var image = canvas.ReadbackCanvas();
        for (var attempt = 0; attempt < 50 && Vector4.Distance(Pixel(image, 2, 62), solid) > 2e-3f; attempt++)
        {
            renderer.Render(request);
            await Task.Delay(40, TestContext.Current.CancellationToken);
            image = canvas.ReadbackCanvas();
        }

        TestScenes.SaveArtifact(image, "canvas-storm-grid-floor");
        var worst = 0f;
        for (var y = 34; y < 64; y++)
        {
            for (var x = 0; x < 64; x++)
            {
                worst = MathF.Max(worst, Vector4.Distance(Pixel(image, x, y), solid));
            }
        }

        Assert.True(worst < 2e-3f, $"Grid lines were drawn over the Storm floor (worst deviation {worst}).");
    }

    [Theory]
    [InlineData(2300, 48)]
    [InlineData(48, 2300)]
    public async Task StormExport_LargerThanOneTile_ShowsTheFrameOnce(int width, int height)
    {
        // Regression: every 2048-pixel tile showed the whole Storm frame, so large exports were squeezed and repeated.
        using var renderer = new D3D12Scene3DRenderer(fixture.RequireProvider());
        renderer.SetScene(TestScenes.Snapshot([TestScenes.Box("/World/Box", Vector3.Zero, new Vector3(0.5f))], [PbrRenderTests.Diffuse(new Vector3(0.5f))], PbrRenderTests.Bind("/World/Box")));
        renderer.SetExternalFrameProvider((request, _) =>
        {
            var pixels = new Half[request.Width * request.Height * 4];
            for (var i = 0; i < request.Width * request.Height; i++)
            {
                pixels[i * 4] = (Half)((i % request.Width) / (float)request.Width);
                pixels[(i * 4) + 1] = (Half)((i / request.Width) / (float)request.Height);
                pixels[(i * 4) + 3] = Half.One;
            }

            return Task.FromResult<ExternalFrame?>(new ExternalFrame(request.Width, request.Height, MemoryMarshal.AsBytes(pixels.AsSpan()).ToArray()));
        });

        var image = await renderer.RenderToImageAsync(
            new Scene3DOfflineRequest(
                TestScenes.Camera(new Vector3(0, 0, 4f), Vector3.Zero),
                width,
                height,
                0,
                Viewport3DSettings.Default,
                EnvironmentPreset.Studio,
                RendererBackend3D.OpenUsdStorm,
                OutputFormat: PixelFormatKind.Rgba16Float),
            null,
            TestContext.Current.CancellationToken);

        foreach (var x in new[] { 3, width / 2, width - 4 })
        {
            foreach (var y in new[] { 3, height / 2, height - 4 })
            {
                var row = MemoryMarshal.Cast<byte, Half>(image.GetRowReadOnly(y));
                Assert.Equal(x / (float)width, (float)row[x * 4], 0.01f);
                Assert.Equal(y / (float)height, (float)row[(x * 4) + 1], 0.01f);
            }
        }
    }

    [Fact]
    public void Grid_IsHiddenUnderACoplanarGround_AtEveryMsaaSample()
    {
        // Regression: the grid was pushed back by a constant 0.03 %, less than the depth change across half a pixel at
        // grazing angles, so MSAA samples of a ground lying on the grid plane let grid lines through.
        using var renderer = new D3D12Scene3DRenderer(fixture.RequireProvider());
        renderer.SetScene(TestScenes.Snapshot([TestScenes.Box("/World/Floor", new Vector3(0, -0.05f, 0), new Vector3(4f, 0.05f, 4f))], [PbrRenderTests.Diffuse(new Vector3(0.5f))], PbrRenderTests.Bind("/World/Floor")));
        using var canvas = Canvas(renderer);
        var request = VolumeAndPickingTests.Request() with { Camera = TestScenes.Camera(new Vector3(0, 2.5f, 3.5f), Vector3.Zero), ShowGrid = true };
        renderer.Render(request);
        var withGrid = canvas.ReadbackCanvas();
        renderer.Render(request with { ShowGrid = false });
        var withoutGrid = canvas.ReadbackCanvas();
        TestScenes.SaveArtifact(withGrid, "canvas-grid-coplanar-floor");

        var worst = 0f;
        for (var y = 34; y < 64; y++)
        {
            for (var x = 0; x < 64; x++)
            {
                worst = MathF.Max(worst, Vector4.Distance(Pixel(withGrid, x, y), Pixel(withoutGrid, x, y)));
            }
        }

        Assert.True(worst < 2e-3f, $"Grid lines were drawn over the floor (worst deviation {worst}).");
    }

    [Fact]
    public void Grid_DoesNotDependOnTheNearPlane()
    {
        // Regression: pixel rays were the difference of a point on the near plane and the camera position. The camera uses a
        // very small near distance inside a scene, so both points were equal but for rounding: the grid broke into dashes
        // and showed through solid ground.
        using var renderer = new D3D12Scene3DRenderer(fixture.RequireProvider());
        renderer.SetScene(TestScenes.Snapshot([TestScenes.Box("/World/Floor", new Vector3(0, -0.05f, 30), new Vector3(2f, 0.05f, 2f))], [PbrRenderTests.Diffuse(new Vector3(0.5f))], PbrRenderTests.Bind("/World/Floor")));
        using var canvas = Canvas(renderer);
        var camera = TestScenes.Camera(new Vector3(20, 2.5f, 35f), new Vector3(20, 0, 31.5f));
        var request = VolumeAndPickingTests.Request() with { ShowGrid = true };
        renderer.Render(request with { Camera = camera.WithClipping(0.5f, 100f) });
        var expected = canvas.ReadbackCanvas();
        renderer.Render(request with { Camera = camera.WithClipping(2e-4f, 100f) });
        var actual = canvas.ReadbackCanvas();
        TestScenes.SaveArtifact(actual, "canvas-grid-small-near-plane");

        var worst = 0f;
        for (var y = 0; y < 64; y++)
        {
            for (var x = 0; x < 64; x++)
            {
                worst = MathF.Max(worst, Vector4.Distance(Pixel(expected, x, y), Pixel(actual, x, y)));
            }
        }

        Assert.True(worst < 0.01f, $"The near plane changed the picture (worst deviation {worst}).");
    }

    [Fact]
    public void PixelRays_AreExact_WithATinyNearPlane_AndAnOffAxisProjection()
    {
        var camera = TestScenes.Camera(new Vector3(20, 2.5f, 35f), new Vector3(20, 0, 31.5f));
        const float Near = 2e-4f;
        var projection = ReverseZProjection.PerspectiveOffCenter(-1.2f * Near, 0.6f * Near, -0.5f * Near, 0.7f * Near, Near, 100f);
        var view = new FrameView(camera.GetViewMatrix(), projection, 640, 480);

        foreach (var ndc in (Vector2[])[new(-1, -1), new(1, 1), new(0.3f, -0.6f), Vector2.Zero])
        {
            var x = -1.2f + ((ndc.X + 1f) * 0.5f * 1.8f);
            var y = -0.5f + ((ndc.Y + 1f) * 0.5f * 1.2f);
            var expected = camera.Position + ((camera.Forward + (camera.Right * x) + (camera.TrueUp * y)) * 3f);
            Assert.True(Vector3.Distance(expected, view.PointAtDepth(ndc, 3f)) < 2e-5f, $"{ndc}: {view.PointAtDepth(ndc, 3f)} instead of {expected}");
        }
    }

    [Fact]
    public async Task StormBackend_ARequestQueuedBehindACancelledFrame_IsStillRendered()
    {
        // A time change supersedes a running Storm frame; the request queued behind it must not be dropped
        // (the App only re-requests on the next scene change, so a lost request left the viewport on the PBR fallback).
        using var renderer = SphereRenderer();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        renderer.SetExternalFrameProvider(async (request, ct) =>
        {
            firstStarted.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return null;
        });
        renderer.Render(VolumeAndPickingTests.Request(backend: RendererBackend3D.OpenUsdStorm));
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        renderer.Render(VolumeAndPickingTests.Request(backend: RendererBackend3D.OpenUsdStorm) with { TimeCode = 12 });

        var replacement = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
        renderer.SetExternalFrameProvider((request, _) =>
        {
            replacement.TrySetResult(request.TimeCode);
            return Task.FromResult<ExternalFrame?>(Solid(request.Width, request.Height, Vector4.One));
        });

        Assert.Equal(12, await replacement.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task StormBackend_OpensASharedTextureFrame()
    {
        var shared = fixture.RequireProvider().SharedDevice;
        const int width = 16;
        const int height = 8;
        using var texture = shared.Device.CreateCommittedResource(
            new HeapProperties(HeapType.Default),
            HeapFlags.Shared,
            ResourceDescription.Texture2D(Vortice.DXGI.Format.R16G16B16A16_Float, width, height, 1, 1),
            ResourceStates.Common);
        nint handle;
        try
        {
            handle = shared.Device.CreateSharedHandle(texture, null, null!); // unnamed
        }
        catch (SharpGen.Runtime.SharpGenException ex)
        {
            Assert.Skip($"Shared NT handles are not supported by this adapter: {ex.Message}");
            return;
        }

        try
        {
            Fill(shared, texture, Solid(width, height, new Vector4(0.7f, 0.1f, 0.3f, 1f)).Pixels!.Value.ToArray());
            using var renderer = new D3D12Scene3DRenderer(fixture.RequireProvider());
            renderer.SetScene(TestScenes.Snapshot());
            renderer.SetExternalFrameProvider((request, _) => Task.FromResult<ExternalFrame?>(new ExternalFrame(width, height, handle)));

            var image = await renderer.RenderToImageAsync(
                new Scene3DOfflineRequest(VolumeAndPickingTests.Request().Camera, width, height, 0, TestScenes.Settings, EnvironmentPreset.Neutral, RendererBackend3D.OpenUsdStorm, OutputFormat: PixelFormatKind.Rgba16Float),
                null,
                TestContext.Current.CancellationToken);

            Assert.Equal(new Vector4(0.7f, 0.1f, 0.3f, 1f), TestScenes.Pixel(image, 8, 4), new ToleranceComparer(2e-3f));
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    [Fact]
    public void Raytracer_AvailabilityFollowsDxrSupport()
    {
        using var renderer = new D3D12Scene3DRenderer(fixture.RequireProvider());

        Assert.True(renderer.IsAvailable(RendererBackend3D.Direct3D12Pbr, out var pbrReason));
        Assert.Null(pbrReason);
        var expected = PreviewClone.Rendering3D.Raytracing.RaytracingSupport.UnavailableReason(fixture.RequireProvider());
        Assert.Equal(expected is null, renderer.IsAvailable(RendererBackend3D.Raytracer, out var reason));
        Assert.Equal(expected, reason);
    }

    [Fact]
    public void AddPreviewCloneRendering3D_RegistersTheFactory_WithBackendReasons()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new D3D12DeviceOptions { ForceWarp = true });
        services.AddSingleton<IScene3DEngine>(new NullScene3DEngine());
        services.AddPreviewCloneRendering3D();
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });

        var factory = provider.GetRequiredService<IScene3DRendererFactory>();

        Assert.Same(provider.GetRequiredService<D3D12Scene3DRendererFactory>(), factory);
        var raytracerExpected = PreviewClone.Rendering3D.Raytracing.RaytracingSupport.UnavailableReason(provider.GetRequiredService<D3D12DeviceProvider>());
        Assert.Equal(raytracerExpected is null, factory.IsAvailable(RendererBackend3D.Raytracer, out var raytracer));
        Assert.Equal(raytracerExpected, raytracer);
        Assert.False(factory.IsAvailable(RendererBackend3D.OpenUsdStorm, out var storm));
        Assert.Equal(RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? Scene3DEngineCapabilities.Arm64Reason : NullScene3DEngine.NotAvailableMessage, storm);
        using var renderer = factory.Create(RendererBackend3D.OpenUsdStorm);
        Assert.IsType<D3D12Scene3DRenderer>(renderer);
        Assert.Equal(RendererBackend3D.Direct3D12Pbr, renderer.Backend);
        Assert.False(renderer.IsAvailable(RendererBackend3D.OpenUsdStorm, out var rendererStorm));
        Assert.Equal(storm, rendererStorm);
    }

    [Fact]
    public void ConvertOutput_EncodesSrgbAndKeepsPremultipliedAlpha()
    {
        var linear = ImageFrameBuffer.Create(1, 1, PixelFormatKind.Rgba16Float);
        var halves = MemoryMarshal.Cast<byte, Half>(linear.GetPixel(0, 0));
        (halves[0], halves[1], halves[2], halves[3]) = ((Half)0.5f, (Half)0.10703f, (Half)4f, (Half)0.5f);

        var premultiplied = D3D12Scene3DRenderer.ConvertOutput(linear, PixelFormatKind.Bgra8Premultiplied).GetPixel(0, 0).ToArray();
        var straight = D3D12Scene3DRenderer.ConvertOutput(linear, PixelFormatKind.Bgra8Straight).GetPixel(0, 0).ToArray();
        var floats = MemoryMarshal.Cast<byte, float>(D3D12Scene3DRenderer.ConvertOutput(linear, PixelFormatKind.Rgba32Float).GetPixel(0, 0)).ToArray();

        // Unpremultiplied (1.0, 0.214, 8.0): sRGB 255, 128, clamped 255; re-premultiplied by 0.5.
        Assert.Equal(new byte[] { 255, 128, 255, 128 }, straight, new ByteTolerance());
        Assert.Equal(new byte[] { 128, 64, 128, 128 }, premultiplied, new ByteTolerance());
        Assert.Equal(new[] { 0.5f, 0.10703f, 4f, 0.5f }, floats, new ToleranceComparer(1e-3f));
        Assert.Same(linear, D3D12Scene3DRenderer.ConvertOutput(linear, PixelFormatKind.Rgba16Float));
    }

    [Fact]
    public void TileMatrix_MapsEachTileOfTheImageOntoFullClipSpace()
    {
        var tile = SceneRenderer.TileMatrix(4096, 3000, 2048, 2048, 2048, 952);

        // The tile's corners (in full-image NDC) land on the tile's NDC corners; the depth is untouched.
        var topLeft = Vector4.Transform(new Vector4(0f, 1f - (2f * 2048 / 3000), 0.3f, 1f), tile);
        var bottomRight = Vector4.Transform(new Vector4(1f, -1f, 0.7f, 1f), tile);
        Assert.Equal(new Vector4(-1f, 1f, 0.3f, 1f), topLeft, new ToleranceComparer(1e-5f));
        Assert.Equal(new Vector4(1f, -1f, 0.7f, 1f), bottomRight, new ToleranceComparer(1e-5f));
    }

    [Fact]
    public void OfflineRender_WiderThanOneTile_IsSeamless()
    {
        using var renderer = new D3D12Scene3DRenderer(fixture.RequireProvider());
        renderer.SetScene(TestScenes.Snapshot());
        var camera = new CameraState(new Vector3(0, 0, 0), new Vector3(-1, 0.3f, 0.2f), Vector3.UnitY, 0.05f, 0.05f, 1000f);

        var image = TestScenes.RenderLinear(renderer, camera, 2100, 8, EnvironmentPreset.Outdoor);

        float Luma(int x) => Vector3.Dot(new Vector3(TestScenes.Pixel(image, x, 4).X, TestScenes.Pixel(image, x, 4).Y, TestScenes.Pixel(image, x, 4).Z), new Vector3(0.2126f, 0.7152f, 0.0722f));
        var seam = MathF.Abs(Luma(2048) - Luma(2047));
        var neighbours = MathF.Max(MathF.Abs(Luma(2047) - Luma(2046)), MathF.Abs(Luma(2049) - Luma(2048)));
        Assert.True(seam <= (neighbours * 3f) + 2e-3f, $"Seam step {seam} vs neighbouring steps {neighbours}.");
        Assert.True(Enumerable.Range(0, 2100).All(x => TestScenes.Pixel(image, x, 4).W == 1f));
    }

    private static ExternalFrame Solid(int width, int height, Vector4 color)
    {
        var pixels = new Half[width * height * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            (pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]) = ((Half)color.X, (Half)color.Y, (Half)color.Z, (Half)color.W);
        }

        return new ExternalFrame(width, height, MemoryMarshal.AsBytes(pixels.AsSpan()).ToArray());
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint handle);

    private static void Fill(D3D12SharedDevice shared, ID3D12Resource texture, byte[] pixels)
    {
        using var context = new GpuContext(shared.Device, shared.DirectQueue, shared.Generation, shared.IsWarp);
        var list = context.BeginImmediate();
        list.ResourceBarrierTransition(texture, ResourceStates.Common, ResourceStates.CopyDest);
        Gpu.UploadSubresources(shared.Device, list, context.Uploads, texture, [pixels]);
        list.ResourceBarrierTransition(texture, ResourceStates.CopyDest, ResourceStates.Common);
        context.ExecuteImmediate();
    }

    private static Vector4 Pixel(ImageFrameBuffer canvas, int x, int y) => TestScenes.Pixel(canvas, x, y);

    private static int CountNear(ImageFrameBuffer image, Vector4 color, int x0, int x1, int y0, int y1)
    {
        var count = 0;
        for (var y = y0; y <= y1; y++)
        {
            for (var x = x0; x <= x1; x++)
            {
                var p = Pixel(image, x, y);
                count += Vector3.Distance(new Vector3(p.X, p.Y, p.Z), new Vector3(color.X, color.Y, color.Z)) < 0.08f ? 1 : 0;
            }
        }

        return count;
    }

    private D3D12Scene3DRenderer SphereRenderer()
    {
        var renderer = new D3D12Scene3DRenderer(fixture.RequireProvider());
        renderer.SetScene(TestScenes.Snapshot([TestScenes.Sphere("/World/Ball")], [PbrRenderTests.Diffuse(new Vector3(0.8f))], PbrRenderTests.Bind("/World/Ball")));
        return renderer;
    }

    private D3D12CanvasRenderer Canvas(D3D12Scene3DRenderer renderer)
    {
        var canvas = new D3D12CanvasRenderer(fixture.RequireProvider(), new D3D12CanvasRendererOptions
        {
            OutputMode = CanvasOutputMode.ScRgbFp16,
            PresentSyncInterval = 0,
            InitialBackdropColor = new ColorRgba(0, 0, 0, 255),
        });
        canvas.Resize(64, 64, 1f, 1f);
        canvas.SetScene(new CanvasScene([], new ViewportTransform()));
        canvas.SetContent(renderer.CanvasContent);
        return canvas;
    }

    private sealed class ByteTolerance : IEqualityComparer<byte>
    {
        public bool Equals(byte x, byte y) => Math.Abs(x - y) <= 1;

        public int GetHashCode(byte obj) => 0;
    }

    private sealed class ToleranceComparer(float tolerance) : IEqualityComparer<Vector4>, IEqualityComparer<float>
    {
        public bool Equals(Vector4 x, Vector4 y) => Vector4.Distance(x, y) <= tolerance;

        public bool Equals(float x, float y) => MathF.Abs(x - y) <= tolerance;

        public int GetHashCode(Vector4 obj) => 0;

        public int GetHashCode(float obj) => 0;
    }
}
