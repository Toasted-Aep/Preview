using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Rendering;
using Vortice.Direct3D12;
using Vortice.Dxc;
using Vortice.Mathematics;

namespace PreviewClone.Rendering3D.Tests;

/// <summary>Serialises the tests that use the forced-WARP device.</summary>
[CollectionDefinition(Name)]
public sealed class WarpCollection : ICollectionFixture<WarpFixture>
{
    /// <summary>The collection name.</summary>
    public const string Name = "Rendering3D WARP device";
}

/// <summary>One forced-WARP device provider for the seam tests (skips with the reason when Direct3D 12 is unavailable).</summary>
public sealed class WarpFixture : IDisposable
{
    private readonly Exception? _error;

    /// <summary>Creates the provider.</summary>
    public WarpFixture()
    {
        try
        {
            // M4-DESIGN §0: forced WARP. PREVIEWCLONE_TEST_GPU=hardware runs a manual real-adapter check (tolerances are WARP's).
            var hardware = string.Equals(Environment.GetEnvironmentVariable("PREVIEWCLONE_TEST_GPU"), "hardware", StringComparison.OrdinalIgnoreCase);
            Provider = new D3D12DeviceProvider(new D3D12DeviceOptions { ForceWarp = !hardware });
        }
        catch (Exception ex)
        {
            _error = ex;
        }
    }

    /// <summary>Gets the provider or <see langword="null"/>.</summary>
    public D3D12DeviceProvider? Provider { get; }

    /// <summary>Returns the provider or skips the test.</summary>
    public D3D12DeviceProvider RequireProvider()
    {
        if (Provider is null)
        {
            Assert.Skip($"Direct3D 12 on WARP is not available on this machine: {_error?.Message}");
        }

        return Provider;
    }

    /// <inheritdoc />
    public void Dispose() => Provider?.Dispose();
}

/// <summary>
/// Smoke tests of the Milestone 4 skeleton: the DI entry point, and the public Rendering seam Rendering3D builds on (shared
/// device objects, the DXC compiler for SM 6.x and DXR libraries, and GPU content drawn into the FP16 canvas).
/// </summary>
[Collection(WarpCollection.Name)]
public sealed class RenderingSeamSmokeTests(WarpFixture fixture)
{
    private static readonly ColorRgba Backdrop = new(0, 0, 0, 255);

    [Fact]
    public void AddPreviewCloneRendering3D_ChainsAndBuildsAProvider()
    {
        var services = new ServiceCollection();

        var returned = services.AddPreviewCloneRendering3D().AddPreviewCloneRendering3D();

        Assert.Same(services, returned);
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
        Assert.NotNull(provider);
    }

    [Fact]
    public void SharedDevice_ExposesTheCurrentGenerationOnWarp()
    {
        var provider = fixture.RequireProvider();

        var shared = provider.SharedDevice;

        Assert.NotNull(shared.Device);
        Assert.NotNull(shared.DirectQueue);
        Assert.Equal(provider.Generation, shared.Generation);
        Assert.True(shared.IsWarp);
        Assert.True(shared.AdapterInfo.IsSoftware);
    }

    [Fact]
    public void HlslCompiler_CompilesARaytracingLibraryAndAComputeShaderWithDefines()
    {
        const string library = """
            struct Payload { float4 color; };
            RaytracingAccelerationStructure Scene : register(t0);
            RWTexture2D<float4> Output : register(u0);
            [shader("raygeneration")] void RayGen()
            {
                RayDesc ray; ray.Origin = float3(0, 0, -1); ray.Direction = float3(0, 0, 1); ray.TMin = 0; ray.TMax = 10;
                Payload p; p.color = 0;
                TraceRay(Scene, RAY_FLAG_NONE, 0xFF, 0, 1, 0, ray, p);
                Output[DispatchRaysIndex().xy] = p.color;
            }
            [shader("miss")] void Miss(inout Payload p) { p.color = float4(1, 1, 1, 1); }
            """;
        const string compute = """
            RWStructuredBuffer<uint> Values : register(u0);
            [numthreads(64, 1, 1)] void Main(uint3 id : SV_DispatchThreadID) { Values[id.x] = VALUE; }
            """;

        var dxil = HlslCompiler.CompileLibrary(library, DxcShaderModel.Model6_3);
        var cs = HlslCompiler.Compile(compute, DxcShaderStage.Compute, "Main", DxcShaderModel.Model6_0, new Dictionary<string, string?> { ["VALUE"] = "7u" });

        Assert.True(HlslCompiler.IsSignedDxilContainer(dxil));
        Assert.True(HlslCompiler.IsSignedDxilContainer(cs));
        Assert.Throws<ShaderCompilationException>(() => HlslCompiler.Compile(compute, DxcShaderStage.Compute, "Main", DxcShaderModel.Model6_0));
    }

    [Fact]
    public void CanvasContent_IsDrawnAfterTheBackdropAndBeneathTiles_AndDetaches()
    {
        using var renderer = new D3D12CanvasRenderer(fixture.RequireProvider(), new D3D12CanvasRendererOptions
        {
            OutputMode = CanvasOutputMode.ScRgbFp16,
            PresentSyncInterval = 0,
            InitialBackdropColor = Backdrop,
        });
        var content = new SolidContent(new Color4(0f, 0.5f, 0f, 1f));
        renderer.Resize(32, 24, 1.5f, 1.5f);
        var red = ImageFrameBuffer.CreateFilled(4, 4, b: 0, g: 0, r: 255, a: 255);

        renderer.SetScene(new CanvasScene([new CanvasTileLayer(new TileKey(Guid.NewGuid(), 0, 0, 0, 0), red, new RectD(0, 0, 4, 4))], new ViewportTransform()));
        Assert.True(((ICanvasRenderer)renderer).SupportsContent);
        renderer.SetContent(content);

        var first = renderer.ReadbackCanvas();
        var second = renderer.ReadbackCanvas();

        AssertNear(new Vector4(1f, 0f, 0f, 1f), Pixel(first, 1, 1));
        AssertNear(new Vector4(0f, 0.5f, 0f, 1f), Pixel(first, 20, 20));
        Assert.Equal(2, content.Frames.Count);
        Assert.True(content.Frames[1].FrameSerial > content.Frames[0].FrameSerial);
        Assert.Equal((32, 24, 1.5f), (content.Frames[0].Width, content.Frames[0].Height, content.Frames[0].CompositionScaleX));
        Assert.Equal(Vortice.DXGI.Format.R16G16B16A16_Float, content.Frames[0].CanvasFormat);
        AssertNear(new Vector4(0f, 0.5f, 0f, 1f), Pixel(second, 20, 20));

        renderer.SetContent(null);
        var detached = renderer.ReadbackCanvas();

        AssertNear(new Vector4(0f, 0f, 0f, 1f), Pixel(detached, 20, 20));
        Assert.Throws<ArgumentException>(() => renderer.SetContent(new NotASource()));
        renderer.SetContent(content);
        renderer.Dispose();
        Assert.True(content.Released > 0);
    }

    private static void AssertNear(Vector4 expected, Vector4 actual)
        => Assert.True(Vector4.Distance(expected, actual) < 2e-3f, $"Expected {expected}, got {actual}.");

    private static Vector4 Pixel(ImageFrameBuffer canvas, int x, int y)
    {
        var halves = MemoryMarshal.Cast<byte, Half>(canvas.GetPixel(x, y));
        return new Vector4((float)halves[0], (float)halves[1], (float)halves[2], (float)halves[3]);
    }

    private sealed class SolidContent(Color4 color) : ICanvasContentSource
    {
        public event EventHandler? RedrawRequested;

        public List<CanvasContentContext> Frames { get; } = [];

        public int Released { get; private set; }

        public void RecordCanvasContent(in CanvasContentContext context)
        {
            Frames.Add(context);
            context.CommandList.ClearRenderTargetView(context.CanvasRtv, color);
            RedrawRequested?.Invoke(this, EventArgs.Empty);
        }

        public void ReleaseDeviceResources() => Released++;
    }

    private sealed class NotASource : ICanvasContent
    {
        public event EventHandler? RedrawRequested
        {
            add { }
            remove { }
        }
    }
}
