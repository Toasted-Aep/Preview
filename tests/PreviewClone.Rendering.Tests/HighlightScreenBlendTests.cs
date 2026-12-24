using System.Numerics;
using System.Runtime.InteropServices;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Color;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Rendering.Tests;

/// <summary>
/// WARP pixel tests of the M2 dark-aware highlight screen pass (<see cref="CanvasHighlightLayer"/>): the display-referred
/// screen formula, opacity, 16-sample anti-aliased edges, union within one highlight, overlapping highlights, layer order, zoom
/// and scroll, HDR values, and scenes without highlights staying unchanged.
/// </summary>
[Collection(GpuCollection.Name)]
public sealed class HighlightScreenBlendTests(WarpDeviceFixture fixture)
{
    /// <summary>The dark paper floor of PDF Dark Appearance.</summary>
    private static readonly ColorRgba Paper = DarkAppearanceParameters.DefaultPaperColor;

    /// <summary>The light ink of PDF Dark Appearance.</summary>
    private static readonly ColorRgba Ink = new(0xED, 0xED, 0xED, 0xFF);

    /// <summary>A muted olive like <c>DarkAwareHighlight.MapFill</c> of the default yellow.</summary>
    private static readonly ColorRgba Olive = new(0x9C, 0x8C, 0x3A, 0xFF);

    private D3D12CanvasRenderer CreateRenderer(int width, int height, CanvasOutputMode mode = CanvasOutputMode.ScRgbFp16)
    {
        var renderer = new D3D12CanvasRenderer(fixture.RequireProvider(), new D3D12CanvasRendererOptions
        {
            OutputMode = mode,
            PresentSyncInterval = 0,
            InitialBackdropColor = new ColorRgba(40, 40, 40, 255),
        });
        renderer.Resize(width, height, 1f, 1f);
        return renderer;
    }

    private static CanvasTileLayer PaperTile(int width, int height, ColorRgba color, Guid? source = null)
        => Canvas.Tile(Canvas.SolidBgra(width, height, color.R, color.G, color.B), new RectD(0, 0, width, height), source: source ?? Guid.NewGuid());

    private static CanvasHighlightLayer Highlight(ColorRgba color, params RectD[] rects)
        => new(rects.Select(QuadD.FromRect).ToArray(), color);

    /// <summary>The expected linear channel after screening <paramref name="page"/> with source <paramref name="source"/> (encoded).</summary>
    private static float Screened(double pageLinear, double source)
    {
        // Independent of the Core reference: encode, 1 - (1 - e)(1 - s), decode.
        var e = ColorSpaces.LinearToSrgb(Math.Clamp(pageLinear, 0, 1));
        var r = 1 - ((1 - e) * (1 - source));
        return (float)ColorSpaces.SrgbToLinear(r);
    }

    private static Vector4 ScreenedPixel(ColorRgba page, ColorRgba color, double alpha, double coverage = 1)
        => new(
            Screened(Canvas.Linear(page.R), color.R / 255.0 * alpha * coverage),
            Screened(Canvas.Linear(page.G), color.G / 255.0 * alpha * coverage),
            Screened(Canvas.Linear(page.B), color.B / 255.0 * alpha * coverage),
            1f);

    [Fact]
    public void Warp_SupportsHighlightLayers()
    {
        using var renderer = CreateRenderer(8, 8);

        Assert.True(renderer.SupportsHighlightLayers);
        Assert.True(((ICanvasRenderer)renderer).SupportsHighlightLayers);
    }

    [Fact]
    public void DisposedRenderer_ReportsNoHighlightSupport_WithoutRecreatingResources()
    {
        var renderer = CreateRenderer(8, 8);
        renderer.Dispose();

        Assert.False(renderer.SupportsHighlightLayers);
    }

    [Fact]
    public void OpaqueHighlight_OnDarkPaper_FollowsTheDisplayReferredScreenFormula()
    {
        using var renderer = CreateRenderer(48, 32);
        renderer.SetScene(Canvas.Scene(PaperTile(48, 32, Paper), Highlight(Olive, new RectD(8, 8, 20, 10))));

        var canvas = renderer.ReadbackCanvas();

        var expected = ScreenedPixel(Paper, Olive, 1.0);
        Canvas.AssertPixel(canvas, 8, 8, expected);
        Canvas.AssertPixel(canvas, 17, 12, expected);
        Canvas.AssertPixel(canvas, 27, 17, expected);
        Canvas.AssertPixel(canvas, 7, 8, Canvas.Linear(Paper));
        Canvas.AssertPixel(canvas, 28, 12, Canvas.Linear(Paper));
        Canvas.AssertPixel(canvas, 12, 18, Canvas.Linear(Paper));

        // The band is lighter than the paper and never brighter than the highlight colour screened onto black would allow.
        var band = Canvas.Pixel(canvas, 12, 12);
        Assert.True(band.X > Canvas.Linear(Paper.R) && band.X < 1f);
        Assert.Equal((1, 1, 1), renderer.LastHighlightStatistics);
        fixture.AssertNoDebugLayerErrors();
    }

    [Fact]
    public void LightInkUnderTheHighlight_StaysLight()
    {
        using var renderer = CreateRenderer(32, 16);
        renderer.SetScene(Canvas.Scene(PaperTile(32, 16, Ink), Highlight(Olive.WithAlpha(140), new RectD(0, 0, 32, 16))));

        var pixel = Canvas.Pixel(renderer.ReadbackCanvas(), 10, 8);

        // Screen can only lighten: the ink stays at least as light as before (encoded >= 0.93), i.e. text stays legible.
        var encoded = ColorSpaces.LinearToSrgb(pixel.Y);
        Assert.InRange(encoded, Ink.G / 255.0 - 0.002, 1.0);
        Canvas.AssertPixel(renderer.ReadbackCanvas(), 10, 8, ScreenedPixel(Ink, Olive, 140 / 255.0));
    }

    [Fact]
    public void LayerOpacityAndColourAlpha_MultiplyIntoTheSource()
    {
        using var renderer = CreateRenderer(32, 16);
        var layer = Highlight(Olive.WithAlpha(128), new RectD(4, 4, 16, 8)) with { Opacity = 0.55f };
        renderer.SetScene(Canvas.Scene(PaperTile(32, 16, Paper), layer));

        var canvas = renderer.ReadbackCanvas();

        Canvas.AssertPixel(canvas, 10, 8, ScreenedPixel(Paper, Olive, 0.55 * 128 / 255.0));
        Assert.Equal(0.55 * 128 / 255.0, layer.EffectiveAlpha, 6);
    }

    [Fact]
    public void FractionalEdges_AreAntiAliasedWithTheSixteenSampleCoverage()
    {
        using var renderer = CreateRenderer(40, 24);
        var rect = new RectD(10.3, 6.0, 15.45, 9.8); // left edge at 10.3, right at 25.75, bottom at 15.8
        renderer.SetScene(Canvas.Scene(PaperTile(40, 24, Paper), Highlight(Olive, rect)));

        var canvas = renderer.ReadbackCanvas();

        var quads = new[] { QuadD.FromRect(rect) };
        foreach (var (x, y) in new[] { (10, 10), (25, 10), (15, 15), (10, 15), (25, 15), (9, 10), (26, 10), (15, 16) })
        {
            var coverage = CanvasHighlightMath.Coverage(quads, x, y);
            Canvas.AssertPixel(canvas, x, y, ScreenedPixel(Paper, Olive, 1.0, coverage));
        }

        // 16 samples with distinct x offsets resolve a vertical edge to 1/16 pixel: 10.3 leaves 11 of 16 samples inside.
        Assert.Equal(11 / 16.0, CanvasHighlightMath.Coverage(quads, 10, 10), 9);
        Assert.Equal(12 / 16.0, CanvasHighlightMath.Coverage(quads, 25, 10), 9);
    }

    [Fact]
    public void QuadsOfOneHighlight_FormAUnion_WithoutDoubleScreenOrSeams()
    {
        using var renderer = CreateRenderer(48, 32);

        // Two overlapping line boxes and a third abutting the second at a fractional row (y = 16.4).
        var layer = Highlight(Olive, new RectD(4, 4, 30, 8), new RectD(10, 8, 30, 8.4), new RectD(10, 16.4, 30, 8));
        renderer.SetScene(Canvas.Scene(PaperTile(48, 32, Paper), layer));

        var canvas = renderer.ReadbackCanvas();

        var once = ScreenedPixel(Paper, Olive, 1.0);
        Canvas.AssertPixel(canvas, 20, 6, once);   // first box only
        Canvas.AssertPixel(canvas, 20, 10, once);  // overlap of the first two: screened once
        Canvas.AssertPixel(canvas, 20, 16, once);  // the abutting row 16.4: fully covered, no lighter or darker seam
        Canvas.AssertPixel(canvas, 20, 20, once);
        Assert.Equal((1, 1, 1), renderer.LastHighlightStatistics);
    }

    [Fact]
    public void OverlappingHighlights_ComposeAsSuccessiveScreens()
    {
        using var renderer = CreateRenderer(48, 24);
        var second = new ColorRgba(0x3A, 0x7C, 0x9C, 0xFF);
        renderer.SetScene(Canvas.Scene(
            PaperTile(48, 24, Paper),
            Highlight(Olive.WithAlpha(150), new RectD(4, 4, 24, 12)),
            Highlight(second.WithAlpha(120), new RectD(16, 8, 24, 12))));

        var canvas = renderer.ReadbackCanvas();

        var a = 150 / 255.0;
        var b = 120 / 255.0;
        Canvas.AssertPixel(canvas, 8, 6, ScreenedPixel(Paper, Olive, a));
        Canvas.AssertPixel(canvas, 36, 18, ScreenedPixel(Paper, second, b));
        var paper = Canvas.Linear(Paper);
        var expected = new Vector4(
            Screened(Screened(paper.X, Olive.R / 255.0 * a), second.R / 255.0 * b),
            Screened(Screened(paper.Y, Olive.G / 255.0 * a), second.G / 255.0 * b),
            Screened(Screened(paper.Z, Olive.B / 255.0 * a), second.B / 255.0 * b),
            1f);
        Canvas.AssertPixel(canvas, 20, 12, expected);
        Assert.Equal((2, 2, 1), renderer.LastHighlightStatistics);
    }

    [Fact]
    public void ManyStackedHighlights_UseOneGroupEach_AndScreenSequentially()
    {
        using var renderer = CreateRenderer(16, 16);
        var layers = new List<CanvasLayer> { PaperTile(16, 16, Paper) };
        for (var i = 0; i < 5; i++)
        {
            layers.Add(Highlight(Olive.WithAlpha(60), new RectD(2, 2, 12, 12)));
        }

        renderer.SetScene(Canvas.Scene([.. layers]));
        var pixel = Canvas.Pixel(renderer.ReadbackCanvas(), 8, 8);

        var expected = (double)Canvas.Linear(Paper.R);
        for (var i = 0; i < 5; i++)
        {
            expected = Screened(expected, Olive.R / 255.0 * 60 / 255.0);
        }

        Assert.Equal(expected, pixel.X, 2e-3);
        Assert.Equal((5, 5, 1), renderer.LastHighlightStatistics);
    }

    [Fact]
    public void DisjointHighlights_ShareOneGroup()
    {
        using var renderer = CreateRenderer(64, 16);
        renderer.SetScene(Canvas.Scene(
            PaperTile(64, 16, Paper),
            Highlight(Olive, new RectD(2, 2, 10, 10)),
            Highlight(Olive, new RectD(20, 2, 10, 10)),
            Highlight(Olive, new RectD(40, 2, 10, 10))));

        var canvas = renderer.ReadbackCanvas();

        Canvas.AssertPixel(canvas, 25, 6, ScreenedPixel(Paper, Olive, 1.0));
        Canvas.AssertPixel(canvas, 45, 6, ScreenedPixel(Paper, Olive, 1.0));
        Canvas.AssertPixel(canvas, 16, 6, Canvas.Linear(Paper));
        Assert.Equal((3, 1, 1), renderer.LastHighlightStatistics);
    }

    [Fact]
    public void HighlightBelowALaterTile_IsCoveredByIt()
    {
        using var renderer = CreateRenderer(32, 16);
        renderer.SetScene(Canvas.Scene(
            PaperTile(32, 16, Paper),
            Highlight(Olive, new RectD(0, 0, 32, 16)),
            Canvas.Tile(Canvas.SolidBgra(8, 8, 255, 0, 0), new RectD(16, 4, 8, 8))));

        var canvas = renderer.ReadbackCanvas();

        Canvas.AssertPixel(canvas, 20, 8, Canvas.Red);
        Canvas.AssertPixel(canvas, 4, 8, ScreenedPixel(Paper, Olive, 1.0));
    }

    [Fact]
    public void ZoomScrollAndRotatedQuads_MatchTheCpuReference()
    {
        const int width = 96;
        const int height = 72;
        using var renderer = CreateRenderer(width, height);
        var viewport = new ViewportTransform { Zoom = 1.7, Pan = new PointD(6.25, 3.5) };
        var page = ColorTestSupport.Palette(64, 48, seed: 3, format: PixelFormatKind.Bgra8Premultiplied);
        var tile = Canvas.Tile(page, new RectD(0, 0, 64, 48));

        // A 30-degree rotated line box plus two axis-aligned boxes, partly off the canvas.
        var rotation = Matrix2D.CreateRotation(30, new PointD(30, 20));
        var layer = new CanvasHighlightLayer(
            [
                QuadD.FromRect(new RectD(12.2, 14.7, 36.9, 7.35)).Transform(rotation),
                QuadD.FromRect(new RectD(3.1, 33.3, 20.6, 6.2)),
                QuadD.FromRect(new RectD(50.4, 40.1, 30, 30)),
            ],
            Olive.WithAlpha(170));

        renderer.SetScene(new CanvasScene([tile], viewport));
        var before = renderer.ReadbackCanvas();
        renderer.SetScene(new CanvasScene([tile, layer], viewport));
        var actual = renderer.ReadbackCanvas();

        var expected = ImageFrameBuffer.Create(width, height, PixelFormatKind.Rgba16Float);
        for (var y = 0; y < height; y++)
        {
            before.GetRow(y).CopyTo(expected.GetRow(y));
        }

        CanvasHighlightMath.Apply(expected, layer, viewport.ViewToScreen);
        AssertCanvasMatches(expected, actual, maxSampleMismatches: 3);
        Assert.Equal((1, 1, 1), renderer.LastHighlightStatistics);
    }

    [Fact]
    public void HdrValuesAboveSdrWhite_KeepTheirExcess_AndSdrValuesNeverExceedWhite()
    {
        using var renderer = CreateRenderer(16, 8);
        var hdr = ImageFrameBuffer.Create(16, 8, PixelFormatKind.Rgba16Float);
        for (var y = 0; y < 8; y++)
        {
            var halves = MemoryMarshal.Cast<byte, Half>(hdr.GetRow(y));
            for (var x = 0; x < 16; x++)
            {
                var v = x < 8 ? 2.5f : 0.9f;
                halves[(x * 4) + 0] = (Half)v;
                halves[(x * 4) + 1] = (Half)v;
                halves[(x * 4) + 2] = (Half)v;
                halves[(x * 4) + 3] = (Half)1f;
            }
        }

        renderer.SetHdrState(new HdrPresentationState(4.0, 240, true));
        renderer.SetScene(Canvas.Scene(Canvas.Tile(hdr, new RectD(0, 0, 16, 8)), Highlight(ColorRgba.White, new RectD(0, 0, 16, 8))));
        var canvas = renderer.ReadbackCanvas();

        // White screened onto SDR white is SDR white; the 1.5 above it is kept, so the HDR pixel is unchanged.
        Assert.Equal(2.5f, Canvas.Pixel(canvas, 3, 4).X, 0.01f);

        // An opaque white highlight lifts SDR content exactly to SDR white, never above it.
        Assert.Equal(1f, Canvas.Pixel(canvas, 12, 4).X, 2e-3f);
    }

    [Fact]
    public void SceneWithoutVisibleHighlights_RendersExactlyAsBefore()
    {
        using var renderer = CreateRenderer(40, 24);
        var source = Guid.NewGuid();
        var page = ColorTestSupport.Palette(40, 24, seed: 5, format: PixelFormatKind.Bgra8Premultiplied);
        var tile = Canvas.Tile(page, new RectD(0, 0, 40, 24), source: source);

        renderer.SetScene(Canvas.Scene(tile));
        var plain = renderer.ReadbackCanvas();
        renderer.SetScene(Canvas.Scene(
            tile,
            Highlight(Olive.WithAlpha(0), new RectD(0, 0, 40, 24)),
            Highlight(Olive, new RectD(100, 100, 10, 10)),
            new CanvasHighlightLayer([], Olive),
            Highlight(Olive, new RectD(5, 5, 10, 10)) with { Opacity = 0f }));
        var withInvisible = renderer.ReadbackCanvas();

        Assert.Equal(plain.Pixels, withInvisible.Pixels);
        Assert.Equal((0, 0, 0), renderer.LastHighlightStatistics);
    }

    [Fact]
    public void MovingTheHighlight_UpdatesTheNextFrame()
    {
        using var renderer = CreateRenderer(48, 16);
        var source = Guid.NewGuid();
        renderer.SetScene(Canvas.Scene(PaperTile(48, 16, Paper, source), Highlight(Olive, new RectD(2, 2, 10, 10))));
        var first = renderer.ReadbackCanvas();
        renderer.SetScene(Canvas.Scene(PaperTile(48, 16, Paper, source), Highlight(Olive, new RectD(30, 2, 10, 10))));
        var second = renderer.ReadbackCanvas();

        Canvas.AssertPixel(first, 6, 6, ScreenedPixel(Paper, Olive, 1.0));
        Canvas.AssertPixel(second, 6, 6, Canvas.Linear(Paper));
        Canvas.AssertPixel(second, 34, 6, ScreenedPixel(Paper, Olive, 1.0));
    }

    [Fact]
    public void ResizeAfterHighlights_RecreatesThePassTextures()
    {
        using var renderer = CreateRenderer(32, 16);
        renderer.SetScene(Canvas.Scene(PaperTile(32, 16, Paper), Highlight(Olive, new RectD(2, 2, 10, 10))));
        _ = renderer.ReadbackCanvas();

        renderer.Resize(64, 40, 1f, 1f);
        renderer.SetScene(Canvas.Scene(PaperTile(64, 40, Paper), Highlight(Olive, new RectD(40, 20, 10, 10))));
        var canvas = renderer.ReadbackCanvas();

        Canvas.AssertPixel(canvas, 45, 25, ScreenedPixel(Paper, Olive, 1.0));
        Canvas.AssertPixel(canvas, 6, 6, Canvas.Linear(Paper));
        fixture.AssertNoDebugLayerErrors();
    }

    [Fact]
    public void Sdr8PresentedFrame_ShowsTheScreenedBandInEncodedValues()
    {
        using var renderer = CreateRenderer(32, 16, CanvasOutputMode.Sdr8);
        renderer.SetScene(Canvas.Scene(PaperTile(32, 16, Paper), Highlight(Olive, new RectD(0, 0, 16, 16))));

        var frame = renderer.ReadbackPresentedFrame();

        Assert.Equal(PixelFormatKind.Bgra8Premultiplied, frame.Format);
        var band = frame.GetPixel(8, 8);
        var paper = frame.GetPixel(24, 8);
        var expectedRed = 255 * (1 - ((1 - (Paper.R / 255.0)) * (1 - (Olive.R / 255.0))));
        Assert.InRange(band[2], expectedRed - 2, expectedRed + 2);
        Assert.InRange(paper[2], Paper.R - 1, Paper.R + 1);
    }

    private static void AssertCanvasMatches(ImageFrameBuffer expected, ImageFrameBuffer actual, int maxSampleMismatches)
    {
        Assert.Equal((expected.Width, expected.Height), (actual.Width, actual.Height));
        var mismatches = new List<string>();
        for (var y = 0; y < expected.Height; y++)
        {
            for (var x = 0; x < expected.Width; x++)
            {
                var e = Canvas.Pixel(expected, x, y);
                var a = Canvas.Pixel(actual, x, y);
                var diff = Vector4.Abs(e - a);
                var max = MathF.Max(MathF.Max(diff.X, diff.Y), MathF.Max(diff.Z, diff.W));
                if (max > 3e-3f)
                {
                    // A sample exactly on an edge may round differently in float32 than in double: at most one sample (1/16 coverage).
                    Assert.True(max < 0.06f, $"Pixel ({x},{y}) is {a}, expected {e}.");
                    mismatches.Add($"({x},{y})");
                }
            }
        }

        Assert.True(mismatches.Count <= maxSampleMismatches, $"{mismatches.Count} pixels differ by one coverage sample: {string.Join(", ", mismatches)}");
    }
}
