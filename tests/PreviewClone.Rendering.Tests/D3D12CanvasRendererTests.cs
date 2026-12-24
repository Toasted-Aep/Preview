using System.Numerics;
using System.Runtime.InteropServices;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using Vortice.DXGI;

namespace PreviewClone.Rendering.Tests;

[Collection(GpuCollection.Name)]
public sealed class D3D12CanvasRendererTests(WarpDeviceFixture fixture)
{
    private static readonly ColorRgba Backdrop = new(128, 64, 32, 255);

    private D3D12CanvasRenderer CreateRenderer(CanvasOutputMode mode = CanvasOutputMode.ScRgbFp16, long tileBudget = D3D12CanvasRendererOptions.DefaultTileCacheBudgetBytes)
        => new(fixture.RequireProvider(), new D3D12CanvasRendererOptions
        {
            OutputMode = mode,
            TileCacheBudgetBytes = tileBudget,
            PresentSyncInterval = 0,
            InitialBackdropColor = Backdrop,
        });

    [Fact]
    public void BeforeResize_HasNoSwapChainAndReadbackThrows()
    {
        using var renderer = CreateRenderer();

        Assert.Equal(0, renderer.SwapChainHandle);
        renderer.RenderFrame(); // No size: a no-op, not an error.
        Assert.Throws<InvalidOperationException>(() => renderer.ReadbackCanvas());
    }

    [Fact]
    public void SolidRedTile_IsLinearRedInsideItsRectAndBackdropOutside()
    {
        using var renderer = CreateRenderer();
        renderer.Resize(64, 48, 1f, 1f);
        renderer.SetScene(Canvas.Scene(Canvas.Tile(Canvas.SolidBgra(16, 16, 255, 0, 0), new RectD(8, 8, 16, 16))));

        var canvas = renderer.ReadbackCanvas();

        Assert.Equal((64, 48), (canvas.Width, canvas.Height));
        Canvas.AssertPixel(canvas, 8, 8, Canvas.Red);
        Canvas.AssertPixel(canvas, 16, 16, Canvas.Red);
        Canvas.AssertPixel(canvas, 23, 23, Canvas.Red);
        var backdrop = Canvas.Linear(Backdrop);
        Canvas.AssertPixel(canvas, 7, 8, backdrop);
        Canvas.AssertPixel(canvas, 24, 23, backdrop);
        Canvas.AssertPixel(canvas, 63, 47, backdrop);
        fixture.AssertNoDebugLayerErrors();
    }

    [Fact]
    public void SetBackdropColor_IsDecodedFromSrgbToLinear()
    {
        using var renderer = CreateRenderer();
        renderer.Resize(8, 8, 1f, 1f);
        var gray = new ColorRgba(188, 188, 188, 255);

        renderer.SetBackdropColor(gray);
        var canvas = renderer.ReadbackCanvas();

        // sRGB 188 is ~0.5 linear: the canvas holds light, not encoded values.
        Canvas.AssertPixel(canvas, 4, 4, new Vector4(Canvas.Linear(188), Canvas.Linear(188), Canvas.Linear(188), 1f));
        Assert.InRange(Canvas.Pixel(canvas, 4, 4).X, 0.49f, 0.51f);

        renderer.SetBackdropColor(ColorRgba.White);
        Canvas.AssertPixel(renderer.ReadbackCanvas(), 0, 0, Vector4.One);
    }

    [Fact]
    public void ZoomAndPan_PlaceTheTileWhereTheViewportTransformSays()
    {
        using var renderer = CreateRenderer();
        renderer.Resize(96, 64, 1f, 1f);
        var viewport = new ViewportTransform { Zoom = 2, Pan = new PointD(10, 6) };
        var destination = new RectD(4, 3, 8, 8);
        renderer.SetScene(new CanvasScene([Canvas.Tile(Canvas.SolidBgra(8, 8, 255, 0, 0), destination)], viewport));

        var canvas = renderer.ReadbackCanvas();

        var onScreen = viewport.ViewToScreen.TransformBounds(destination);
        Assert.Equal(new RectD(18, 12, 16, 16), onScreen);
        var backdrop = Canvas.Linear(Backdrop);
        Canvas.AssertPixel(canvas, 18, 12, Canvas.Red);
        Canvas.AssertPixel(canvas, 33, 27, Canvas.Red);
        Canvas.AssertPixel(canvas, 17, 12, backdrop);
        Canvas.AssertPixel(canvas, 18, 11, backdrop);
        Canvas.AssertPixel(canvas, 34, 27, backdrop);
        Canvas.AssertPixel(canvas, 33, 28, backdrop);
    }

    [Fact]
    public void LayersCompositeInOrderWithPremultipliedOpacity()
    {
        using var renderer = CreateRenderer();
        renderer.Resize(48, 16, 1f, 1f);
        var red = Canvas.Tile(Canvas.SolidBgra(16, 16, 255, 0, 0), new RectD(0, 0, 32, 16));
        var blue = Canvas.Tile(Canvas.SolidBgra(16, 16, 0, 0, 255), new RectD(8, 0, 8, 16));
        var halfGreen = Canvas.Tile(Canvas.SolidBgra(16, 16, 0, 255, 0), new RectD(24, 0, 16, 16)) with { Opacity = 0.5f };
        var solid = new CanvasSolidColorLayer(new RectD(44, 0, 4, 16), new ColorRgba(255, 255, 255, 255));
        renderer.SetScene(Canvas.Scene(red, blue, halfGreen, solid));

        var canvas = renderer.ReadbackCanvas();

        Canvas.AssertPixel(canvas, 2, 8, Canvas.Red);
        Canvas.AssertPixel(canvas, 12, 8, Canvas.Blue); // The later layer wins the overlap.
        Canvas.AssertPixel(canvas, 28, 8, new Vector4(0.5f, 0.5f, 0f, 1f)); // 50 % green over red, blended in linear light.
        var backdrop = Canvas.Linear(Backdrop);
        Canvas.AssertPixel(canvas, 36, 8, (Canvas.Green * 0.5f) + (backdrop * 0.5f));
        Canvas.AssertPixel(canvas, 46, 8, Vector4.One);
    }

    [Fact]
    public void TileCache_ReusesUploadsAndReuploadsWhenRevisionChanges()
    {
        using var renderer = CreateRenderer();
        renderer.Resize(32, 32, 1f, 1f);
        var source = Guid.NewGuid();
        var tile = Canvas.Tile(Canvas.SolidBgra(16, 16, 255, 0, 0), new RectD(0, 0, 16, 16), source: source);

        renderer.SetScene(Canvas.Scene(tile));
        renderer.RenderFrame();
        renderer.SetScene(Canvas.Scene(tile with { Destination = new RectD(8, 8, 16, 16) }));
        renderer.RenderFrame();
        var afterHit = renderer.Statistics;

        var changed = Canvas.Tile(Canvas.SolidBgra(16, 16, 0, 0, 255), new RectD(0, 0, 16, 16), revision: 1, source: source);
        renderer.SetScene(Canvas.Scene(changed));
        var canvas = renderer.ReadbackCanvas();

        Assert.Equal(1, afterHit.TileUploads);
        Assert.Equal(1, afterHit.TileCacheHits);
        Assert.Equal(2, renderer.Statistics.TileUploads);
        Canvas.AssertPixel(canvas, 4, 4, Canvas.Blue);
    }

    [Fact]
    public void TileCache_EvictsLeastRecentlyUsedTilesOverTheByteBudget()
    {
        const int TileBytes = 16 * 16 * 4;
        using var renderer = CreateRenderer(tileBudget: 2 * TileBytes);
        renderer.Resize(64, 16, 1f, 1f);
        var a = Canvas.Tile(Canvas.SolidBgra(16, 16, 255, 0, 0), new RectD(0, 0, 16, 16), column: 0);
        var b = Canvas.Tile(Canvas.SolidBgra(16, 16, 0, 255, 0), new RectD(16, 0, 16, 16), column: 1);
        var c = Canvas.Tile(Canvas.SolidBgra(16, 16, 0, 0, 255), new RectD(32, 0, 16, 16), column: 2);

        renderer.SetScene(Canvas.Scene(a, b));
        renderer.RenderFrame();
        renderer.SetScene(Canvas.Scene(b, c)); // Over budget: a (least recently used, not drawn) is evicted.
        renderer.RenderFrame();
        var afterEviction = renderer.Statistics;
        renderer.SetScene(Canvas.Scene(a, c)); // a must be uploaded again; b is evicted now.
        var canvas = renderer.ReadbackCanvas();
        renderer.WaitForIdle();

        Assert.Equal(1, afterEviction.TileEvictions);
        Assert.Equal(2, afterEviction.CachedTileCount);
        Assert.Equal(2 * TileBytes, afterEviction.CachedTileBytes);
        Assert.Equal(4, renderer.Statistics.TileUploads);
        Assert.Equal(2, renderer.Statistics.TileEvictions);
        Canvas.AssertPixel(canvas, 8, 8, Canvas.Red);
        Canvas.AssertPixel(canvas, 40, 8, Canvas.Blue);
        Canvas.AssertPixel(canvas, 24, 8, Canvas.Linear(Backdrop));
    }

    [Fact]
    public void ReleaseTiles_KeepsWhatIsStillShownAndDropsItWithTheNextScene()
    {
        const int TileBytes = 16 * 16 * 4;
        using var renderer = CreateRenderer();
        renderer.Resize(32, 16, 1f, 1f);
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        renderer.SetScene(Canvas.Scene(Canvas.Tile(Canvas.SolidBgra(16, 16, 255, 0, 0), new RectD(0, 0, 16, 16), source: first)));
        renderer.RenderFrame();

        renderer.ReleaseTiles([first]); // closed, but its last picture is on the screen until there is another one
        Canvas.AssertPixel(renderer.ReadbackCanvas(), 8, 8, Canvas.Red);
        Assert.Equal(1, renderer.Statistics.CachedTileCount);

        renderer.SetScene(Canvas.Scene(Canvas.Tile(Canvas.SolidBgra(16, 16, 0, 0, 255), new RectD(0, 0, 16, 16), source: second)));
        Assert.Equal(0, renderer.Statistics.CachedTileCount);
        Canvas.AssertPixel(renderer.ReadbackCanvas(), 8, 8, Canvas.Blue);
        Assert.Equal((1, (long)TileBytes), (renderer.Statistics.CachedTileCount, renderer.Statistics.CachedTileBytes));

        renderer.SetScene(CanvasScene.Empty);
        renderer.ReleaseTiles([second]); // nothing shows it any more: at once
        Assert.Equal(0, renderer.Statistics.CachedTileCount);
        renderer.WaitForIdle();
    }

    [Fact]
    public void FloatTiles_KeepLinearHdrValues()
    {
        using var renderer = CreateRenderer();
        renderer.Resize(32, 8, 1f, 1f);
        var half = ImageFrameBuffer.Create(8, 8, PixelFormatKind.Rgba16Float);
        var single = ImageFrameBuffer.Create(8, 8, PixelFormatKind.Rgba32Float);
        for (var y = 0; y < 8; y++)
        {
            var halves = MemoryMarshal.Cast<byte, Half>(half.GetRow(y));
            var floats = MemoryMarshal.Cast<byte, float>(single.GetRow(y));
            for (var x = 0; x < 8; x++)
            {
                halves[(x * 4) + 0] = (Half)2.5f;
                halves[(x * 4) + 1] = (Half)0.5f;
                halves[(x * 4) + 2] = (Half)0.125f;
                halves[(x * 4) + 3] = (Half)1f;
                floats[(x * 4) + 0] = 0.25f;
                floats[(x * 4) + 1] = 4f;
                floats[(x * 4) + 2] = 0f;
                floats[(x * 4) + 3] = 1f;
            }
        }

        renderer.SetScene(Canvas.Scene(
            Canvas.Tile(half, new RectD(0, 0, 8, 8), column: 0),
            Canvas.Tile(single, new RectD(16, 0, 8, 8), column: 1)));
        var canvas = renderer.ReadbackCanvas();

        Canvas.AssertPixel(canvas, 4, 4, new Vector4(2.5f, 0.5f, 0.125f, 1f), 5e-3f); // Above SDR white: scRGB headroom survives.
        Canvas.AssertPixel(canvas, 20, 4, new Vector4(0.25f, 4f, 0f, 1f), 5e-3f);
    }

    [Theory]
    [InlineData(CanvasOutputMode.ScRgbFp16, Format.R16G16B16A16_Float)]
    [InlineData(CanvasOutputMode.Sdr8, Format.B8G8R8A8_UNorm)]
    public void CompositionSwapChain_IsCreatedScaledAndPresents(CanvasOutputMode mode, Format expectedFormat)
    {
        using var renderer = CreateRenderer(mode);
        var swapChainChanges = 0;
        renderer.SwapChainChanged += (_, _) => swapChainChanges++;

        renderer.Resize(120, 80, 1.5f, 2f);
        if (renderer.SwapChainError is { } error)
        {
            Assert.Skip($"Composition swap chains are not available here: {error}");
        }

        Assert.NotEqual(0, renderer.SwapChainHandle);
        Assert.Equal(1, swapChainChanges);
        Assert.Equal(mode, renderer.OutputMode);
        var description = renderer.SwapChainDescription!.Value;
        Assert.Equal(expectedFormat, description.Format);
        Assert.Equal(SwapEffect.FlipSequential, description.SwapEffect);
        Assert.Equal((120u, 80u), (description.Width, description.Height));
        var matrix = renderer.SwapChainMatrixTransform!.Value;
        Assert.Equal(1f / 1.5f, matrix.M11, 1e-5f);
        Assert.Equal(0.5f, matrix.M22, 1e-5f);

        renderer.SetScene(Canvas.Scene(Canvas.Tile(Canvas.SolidBgra(16, 16, 255, 0, 0), new RectD(0, 0, 16, 16))));
        renderer.RenderFrame();
        renderer.RenderFrame();
        renderer.RenderFrame();
        renderer.WaitForIdle();

        Assert.Equal(3, renderer.Statistics.FramesPresented);
        Canvas.AssertPixel(renderer.ReadbackCanvas(), 4, 4, Canvas.Red);
        fixture.AssertNoDebugLayerErrors();
    }

    [Fact]
    public void RepeatedResize_RecreatesTheCanvasAndKeepsTheSwapChain()
    {
        using var renderer = CreateRenderer();
        var swapChainChanges = 0;
        renderer.SwapChainChanged += (_, _) => swapChainChanges++;
        renderer.SetScene(Canvas.Scene(Canvas.Tile(Canvas.SolidBgra(16, 16, 255, 0, 0), new RectD(0, 0, 16, 16))));

        foreach (var (w, h) in new[] { (32, 32), (200, 50), (17, 333), (0, 0), (64, 64), (64, 64), (31, 29) })
        {
            renderer.Resize(w, h, 1.25f, 1.25f);
            renderer.RenderFrame();
            if (w > 0 && h > 0)
            {
                var canvas = renderer.ReadbackCanvas();
                Assert.Equal((w, h), (canvas.Width, canvas.Height));
                Canvas.AssertPixel(canvas, 8, 8, Canvas.Red);
                Canvas.AssertPixel(canvas, w - 1, h - 1, Canvas.Linear(Backdrop));
            }
        }

        // ResizeBuffers keeps the swap chain: the App attaches it once.
        Assert.Equal(renderer.SwapChainError is null ? 1 : 0, swapChainChanges);
        Assert.Equal(1, renderer.Statistics.TileUploads);
        fixture.AssertNoDebugLayerErrors();
    }

    [Fact]
    public void Dispose_IsIdempotentAndRejectsLaterUse()
    {
        var renderer = CreateRenderer();
        renderer.Resize(32, 32, 1f, 1f);
        renderer.SetScene(Canvas.Scene(Canvas.Tile(Canvas.SolidBgra(16, 16, 255, 0, 0), new RectD(0, 0, 16, 16))));
        renderer.RenderFrame();

        renderer.Dispose();
        renderer.Dispose();

        Assert.Throws<ObjectDisposedException>(() => renderer.RenderFrame());
        Assert.Throws<ObjectDisposedException>(() => renderer.SetScene(CanvasScene.Empty));
        Assert.True(fixture.RequireProvider().CheckDeviceStatus());
    }

    [Fact]
    public void Factory_CreatesIndependentRenderersOnTheSharedDevice()
    {
        var factory = new D3D12CanvasRendererFactory(fixture.RequireProvider(), new D3D12CanvasRendererOptions { OutputMode = CanvasOutputMode.Sdr8, PresentSyncInterval = 0 });

        using var first = factory.Create();
        using var second = factory.Create();
        first.Resize(16, 16, 1f, 1f);
        second.Resize(16, 16, 1f, 1f);
        first.SetBackdropColor(ColorRgba.Black);
        second.SetBackdropColor(ColorRgba.White);

        Assert.IsType<D3D12CanvasRenderer>(first);
        Assert.Equal(CanvasOutputMode.Sdr8, first.OutputMode);
        Canvas.AssertPixel(first.ReadbackCanvas(), 0, 0, new Vector4(0, 0, 0, 1));
        Canvas.AssertPixel(second.ReadbackCanvas(), 0, 0, Vector4.One);
    }
}
