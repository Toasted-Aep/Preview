using System.Numerics;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Rendering.Tests;

/// <summary>
/// WARP pixel tests of <see cref="CanvasOverlayLayer"/>: overlay pixels (markup under the toolbar) composited into the canvas
/// before the Liquid Glass pass, blended like the desktop compositor blends an overlay surface above the canvas.
/// </summary>
[Collection(GpuCollection.Name)]
public sealed class OverlayLayerTests(WarpDeviceFixture fixture)
{
    private static readonly ColorRgba Red = new(0xE0, 0x10, 0x20, 0xFF);

    private D3D12CanvasRenderer CreateRenderer(int width, int height, float scale = 1f)
    {
        var renderer = new D3D12CanvasRenderer(fixture.RequireProvider(), new D3D12CanvasRendererOptions
        {
            OutputMode = CanvasOutputMode.ScRgbFp16,
            PresentSyncInterval = 0,
            InitialBackdropColor = ColorRgba.White,
        });
        renderer.Resize(width, height, scale, scale);
        return renderer;
    }

    /// <summary>Creates transparent overlay pixels with one filled rectangle (premultiplied).</summary>
    private static ImageFrameBuffer Pixels(int width, int height, RectD rect, ColorRgba color)
    {
        var buffer = ImageFrameBuffer.Create(width, height, PixelFormatKind.Bgra8Premultiplied);
        for (var y = (int)rect.Y; y < (int)rect.Bottom; y++)
        {
            for (var x = (int)rect.X; x < (int)rect.Right; x++)
            {
                var p = buffer.GetPixel(x, y);
                p[0] = (byte)Math.Round(color.B * color.A / 255.0);
                p[1] = (byte)Math.Round(color.G * color.A / 255.0);
                p[2] = (byte)Math.Round(color.R * color.A / 255.0);
                p[3] = color.A;
            }
        }

        return buffer;
    }

    private static float Encoded(float linear) => (float)ColorSpaces.LinearToSrgb(linear);

    [Fact]
    public void Warp_SupportsOverlayLayers_UntilDisposed()
    {
        var renderer = CreateRenderer(8, 8);
        Assert.True(((ICanvasRenderer)renderer).SupportsOverlayLayers);
        renderer.Dispose();
        Assert.False(renderer.SupportsOverlayLayers);
    }

    [Fact]
    public void OpaqueAndTranslucentPixels_BlendInSrgbSpace_LikeTheDesktopCompositor()
    {
        using var renderer = CreateRenderer(64, 48);
        var paper = new ColorRgba(0xF0, 0xE0, 0xC0, 0xFF);
        var tile = Canvas.Tile(Canvas.SolidBgra(64, 48, paper.R, paper.G, paper.B), new RectD(0, 0, 64, 48), source: Guid.NewGuid());
        var pixels = Pixels(40, 20, new RectD(0, 0, 20, 20), Red);
        foreach (var x in Enumerable.Range(20, 20))
        {
            for (var y = 0; y < 20; y++)
            {
                Pixels(1, 1, new RectD(0, 0, 1, 1), Red.WithAlpha(107)).GetPixel(0, 0).CopyTo(pixels.GetPixel(x, y));
            }
        }

        renderer.SetScene(Canvas.Scene(tile, new CanvasOverlayLayer(pixels, 4, 6)));
        var canvas = renderer.ReadbackCanvas();

        Canvas.AssertPixel(canvas, 10, 10, Canvas.Linear(Red));
        var blended = Canvas.Pixel(canvas, 30, 10);
        var a = 107 / 255f;
        Assert.Equal((MathF.Round(Red.R * a) / 255f) + (paper.R / 255f * (1 - a)), Encoded(blended.X), 0.003f);
        Assert.Equal((MathF.Round(Red.G * a) / 255f) + (paper.G / 255f * (1 - a)), Encoded(blended.Y), 0.003f);
        Assert.Equal((MathF.Round(Red.B * a) / 255f) + (paper.B / 255f * (1 - a)), Encoded(blended.Z), 0.003f);
        Assert.Equal(1f, blended.W, 0.002f);

        // Placed at (4, 6), 40 x 20 pixels, nothing outside.
        Canvas.AssertPixel(canvas, 3, 10, Canvas.Linear(paper));
        Canvas.AssertPixel(canvas, 44, 10, Canvas.Linear(paper));
        Canvas.AssertPixel(canvas, 10, 5, Canvas.Linear(paper));
        Canvas.AssertPixel(canvas, 10, 26, Canvas.Linear(paper));
        fixture.AssertNoDebugLayerErrors();
    }

    [Fact]
    public void HdrDisplay_BlendsInLinearLight()
    {
        using var renderer = CreateRenderer(16, 16);
        renderer.SetHdrState(new HdrPresentationState(4, 200, true));
        renderer.SetScene(Canvas.Scene(new CanvasOverlayLayer(Pixels(16, 16, new RectD(0, 0, 16, 16), new ColorRgba(0, 0, 0, 128)), 0, 0)));

        var pixel = Canvas.Pixel(renderer.ReadbackCanvas(), 8, 8);

        Assert.Equal(1 - (128 / 255f), pixel.X, 0.004f);
    }

    [Fact]
    public void OverlayPixels_IgnoreTheViewport_AreClipped_AndStayOnTopOfLaterLayers()
    {
        using var renderer = CreateRenderer(40, 30);
        var tile = Canvas.Tile(Canvas.SolidBgra(40, 30, 0, 0, 255), new RectD(0, 0, 40, 30), source: Guid.NewGuid());
        var overlay = new CanvasOverlayLayer(Pixels(20, 20, new RectD(0, 0, 20, 20), Red), -5, 20);
        renderer.SetScene(Canvas.Scene(overlay, tile)); // listed below the tile, still composited above it

        var canvas = renderer.ReadbackCanvas();

        Canvas.AssertPixel(canvas, 0, 20, Canvas.Linear(Red));
        Canvas.AssertPixel(canvas, 14, 29, Canvas.Linear(Red));
        Canvas.AssertPixel(canvas, 15, 25, Canvas.Linear(new ColorRgba(0, 0, 255, 255)));
        Canvas.AssertPixel(canvas, 5, 19, Canvas.Linear(new ColorRgba(0, 0, 255, 255)));
        fixture.AssertNoDebugLayerErrors();
    }

    [Fact]
    public void ChangingPixelsAndSizesAcrossFrames_ShowsTheLatestPixels()
    {
        using var renderer = CreateRenderer(64, 64);
        var green = new ColorRgba(0, 200, 0, 255);
        var first = Pixels(64, 10, new RectD(0, 0, 64, 10), Red);
        renderer.SetScene(Canvas.Scene(new CanvasOverlayLayer(first, 0, 0)));
        renderer.RenderFrame();
        renderer.SetScene(Canvas.Scene(new CanvasOverlayLayer(first, 0, 4))); // the same pixels, moved
        Canvas.AssertPixel(renderer.ReadbackCanvas(), 5, 12, Canvas.Linear(Red));
        renderer.SetScene(Canvas.Scene(new CanvasOverlayLayer(Pixels(64, 40, new RectD(0, 0, 64, 40), green), 0, 0))); // grows
        renderer.RenderFrame();
        Canvas.AssertPixel(renderer.ReadbackCanvas(), 5, 39, Canvas.Linear(green));
        renderer.SetScene(Canvas.Scene(new CanvasOverlayLayer(first, 0, 0), new CanvasOverlayLayer(Pixels(64, 5, new RectD(0, 0, 64, 5), green), 0, 0)));
        var canvas = renderer.ReadbackCanvas();
        Canvas.AssertPixel(canvas, 5, 2, Canvas.Linear(green));
        Canvas.AssertPixel(canvas, 5, 8, Canvas.Linear(Red));
        Canvas.AssertPixel(canvas, 5, 20, Vector4.One);

        renderer.Resize(32, 32, 1f, 1f);
        renderer.SetScene(Canvas.Scene(new CanvasOverlayLayer(first, 0, 0)));
        Canvas.AssertPixel(renderer.ReadbackCanvas(), 5, 5, Canvas.Linear(Red));
        renderer.SetScene(Canvas.Scene());
        Canvas.AssertPixel(renderer.ReadbackCanvas(), 5, 5, Vector4.One);
        fixture.AssertNoDebugLayerErrors();
    }

    /// <summary>
    /// The reported bug: markup under the toolbar must go through the glass. A hard-edged bar in the band must come out
    /// blurred, exactly like the same bar painted on the page; below the fade it stays sharp.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MarkupUnderTheToolbarBand_IsBlurredByTheGlass_LikeThePage(bool dark)
    {
        const int width = 200;
        const int height = 160;
        var paper = dark ? new ColorRgba(0x1C, 0x1C, 0x1E, 0xFF) : ColorRgba.White;
        var bar = new RectD(90, 0, 20, height);
        var glass = new GlassScene([new GlassCapsule(1, new RectD(120, 10, 60, 32), 16, GlassCapsuleKind.Toolbar)], 0.3f, 200, 52, dark, true);

        ImageFrameBuffer Render(params CanvasLayer[] layers)
        {
            using var renderer = CreateRenderer(width, height);
            renderer.SetGlassScene(glass);
            renderer.SetScene(Canvas.Scene(layers));
            return renderer.ReadbackCanvas();
        }

        CanvasTileLayer Paper() => Canvas.Tile(Canvas.SolidBgra(width, height, paper.R, paper.G, paper.B), new RectD(0, 0, width, height), source: Guid.NewGuid());
        var onPage = Render(Paper(), new CanvasSolidColorLayer(bar, Red));
        var asOverlay = Render(Paper(), new CanvasOverlayLayer(Pixels(width, height, bar, Red), 0, 0));

        for (var y = 2; y < height; y += 7)
        {
            for (var x = 0; x < width; x += 3)
            {
                Assert.True(Vector4.Distance(Canvas.Pixel(onPage, x, y), Canvas.Pixel(asOverlay, x, y)) < 0.01f, $"({x}, {y}) differs from the page rendition.");
            }
        }

        // Blurred: the bar's colour reaches well outside its edge in the band, and its edge is a ramp; below it is sharp.
        var clean = Render(Paper());
        Assert.True(Vector4.Distance(Canvas.Pixel(asOverlay, 84, 20), Canvas.Pixel(clean, 84, 20)) > 0.02f);
        var step = Vector4.Distance(Canvas.Pixel(asOverlay, 89, 20), Canvas.Pixel(asOverlay, 90, 20));
        var sharpStep = Vector4.Distance(Canvas.Pixel(asOverlay, 89, 120), Canvas.Pixel(asOverlay, 90, 120));
        Assert.True(step < sharpStep * 0.2f, $"edge in the band {step}, below {sharpStep}");
        fixture.AssertNoDebugLayerErrors();
    }
}
