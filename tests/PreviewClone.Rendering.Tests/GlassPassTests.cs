using System.Numerics;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Rendering.Internal;

namespace PreviewClone.Rendering.Tests;

/// <summary>The Liquid Glass pass (M2-DESIGN §2) on forced WARP: pyramid blur, refraction, rim, tint, band, luminance readback.</summary>
[Collection(GpuCollection.Name)]
public sealed class GlassPassTests(WarpDeviceFixture fixture)
{
    private const int Width = 320;
    private const int Height = 120;

    // A 160 x 40 DIP full capsule (x 80..240, y 10..50) in the toolbar band: bevel = min(25 % of 40, 16) = 10 px at scale 1.
    private static readonly GlassCapsule Capsule = new(1, new RectD(80, 10, 160, 40), 20, GlassCapsuleKind.Toolbar);

    private D3D12CanvasRenderer CreateRenderer(ImageFrameBuffer content, float scale = 1f, CanvasOutputMode mode = CanvasOutputMode.ScRgbFp16)
    {
        var renderer = new D3D12CanvasRenderer(fixture.RequireProvider(), new D3D12CanvasRendererOptions { OutputMode = mode, PresentSyncInterval = 0 });
        renderer.Resize(content.Width, content.Height, scale, scale);
        renderer.SetScene(Canvas.Scene(Canvas.Tile(content, new RectD(0, 0, content.Width, content.Height))));
        return renderer;
    }

    private static GlassScene Scene(float intensity = 0.5f, double scroll = 0, bool enabled = true, bool dark = false, params GlassCapsule[] capsules)
        => new(capsules, intensity, scroll, GlassScene.DefaultToolbarBandHeightDips, dark, enabled);

    [Fact]
    public void DisabledScene_IsByteIdenticalToNoSceneAndCostsNothing()
    {
        var content = Checkerboard(Width, Height, 4);
        using var baseline = CreateRenderer(content);
        var expected = baseline.ReadbackCanvas().Pixels;

        using var disabled = CreateRenderer(content);
        disabled.SetGlassScene(Scene(scroll: 40, enabled: false, capsules: Capsule));
        Assert.Equal(expected, disabled.ReadbackCanvas().Pixels);
        disabled.RenderFrame();
        Assert.Equal(0, disabled.GlassPass!.RecordedFrames);
        Assert.False(disabled.GlassPass.HasDeviceResources); // no shaders, no textures, no commands

        using var empty = CreateRenderer(content);
        empty.SetGlassScene(Scene(scroll: 0)); // enabled, but no capsules and no scroll: nothing to draw
        Assert.Equal(expected, empty.ReadbackCanvas().Pixels);
        Assert.False(empty.GlassPass!.HasDeviceResources);
        fixture.AssertNoDebugLayerErrors();
    }

    [Fact]
    public void Capsule_BlursInsideAndLeavesOutsideSharpAndUntouched()
    {
        var content = Checkerboard(Width, Height, 4);
        using var baseline = CreateRenderer(content);
        var reference = baseline.ReadbackCanvas();
        using var renderer = CreateRenderer(content);
        renderer.SetGlassScene(Scene(capsules: Capsule));

        var canvas = renderer.ReadbackCanvas();

        var inside = LumaStdDev(canvas, 120, 25, 200, 35);
        var outsideReference = LumaStdDev(reference, 100, 80, 140, 110);
        Assert.True(inside < 0.25 * outsideReference, $"Interior std {inside} vs sharp content {outsideReference}.");
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                if (x is >= 70 and < 250 && y < 60)
                {
                    continue; // capsule + shadow + anti-aliasing neighbourhood
                }

                Assert.True(canvas.GetPixel(x, y).SequenceEqual(reference.GetPixel(x, y)), $"Pixel ({x},{y}) outside the capsule changed.");
            }
        }

        Assert.Equal(1, renderer.GlassPass!.RecordedFrames);
        fixture.AssertNoDebugLayerErrors();
    }

    [Fact]
    public void Intensity_ZeroIsMuchBlurrierThanOne()
    {
        var content = Checkerboard(Width, Height, 4);
        using var renderer = CreateRenderer(content);

        renderer.SetGlassScene(Scene(intensity: 0f, capsules: Capsule));
        var frosted = LumaStdDev(renderer.ReadbackCanvas(), 120, 25, 200, 35);
        renderer.SetGlassScene(Scene(intensity: 1f, capsules: Capsule));
        var clear = LumaStdDev(renderer.ReadbackCanvas(), 120, 25, 200, 35);

        Assert.True(clear > 0.1, $"Ultraclear interior lost its detail ({clear}).");
        Assert.True(frosted < 0.3 * clear, $"Frosted std {frosted} vs ultraclear {clear}.");
        fixture.AssertNoDebugLayerErrors();
    }

    [Fact]
    public void Rim_IsBrighterThanTheInterior()
    {
        using var renderer = CreateRenderer(Canvas.SolidBgra(Width, Height, 90, 90, 90));
        renderer.SetGlassScene(Scene(capsules: Capsule));

        var canvas = renderer.ReadbackCanvas();

        var interior = Luma(Canvas.Pixel(canvas, 160, 30));
        foreach (var (x, y) in new[] { (160, 10), (160, 49), (80, 30), (239, 30) }) // the outermost covered pixel on each side
        {
            var rim = Luma(Canvas.Pixel(canvas, x, y));
            Assert.True(rim > interior + 0.04, $"Rim ({x},{y}) luma {rim} is not brighter than the interior {interior}.");
        }

        fixture.AssertNoDebugLayerErrors();
    }

    [Fact]
    public void Refraction_DisplacesAVerticalEdgeNearTheRim()
    {
        // Black left of x = 86, white from 86 (6 px inside the capsule's left rim at x = 80, within the 10 px bevel).
        var content = ImageFrameBuffer.Create(Width, Height, PixelFormatKind.Bgra8Premultiplied);
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                var v = (byte)(x >= 86 ? 255 : 0);
                content.GetPixel(x, y)[..4].Fill(v);
                content.GetPixel(x, y)[3] = 255;
            }
        }

        using var renderer = CreateRenderer(content);
        renderer.SetGlassScene(Scene(intensity: 1f, capsules: Capsule));

        var canvas = renderer.ReadbackCanvas();

        var crossing = Crossing(canvas, 30, 81, 110);
        Assert.True(crossing < 86 - 1.5, $"The edge at x = 86 appears at {crossing}: no inward Snell displacement near the rim.");
        fixture.AssertNoDebugLayerErrors();
    }

    [Fact]
    public void Luminance_IncludesTheScrollEdgeBandTheCapsuleShows()
    {
        // Black content: without the band the capsule measures ~0; with the light band at full strength the capsule shows (and
        // must report) a light backdrop, and with the dark band it stays dark.
        var black = ImageFrameBuffer.Create(Width, Height, PixelFormatKind.Bgra8Premultiplied);
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                black.GetPixel(x, y)[3] = 255;
            }
        }

        double Measure(double scroll, bool dark)
        {
            using var renderer = CreateRenderer(black);
            IReadOnlyList<GlassLuminanceSample>? last = null;
            renderer.GlassLuminanceSampled += (_, samples) => last = samples;
            renderer.SetGlassScene(Scene(scroll: scroll, dark: dark, capsules: new GlassCapsule(3, new RectD(20, 6, 80, 28), 14, GlassCapsuleKind.Toolbar)));
            for (var i = 0; i < 5 && last is null; i++)
            {
                renderer.RenderFrame();
                renderer.WaitForIdle();
                renderer.PollGlassLuminance();
            }

            return Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<GlassLuminanceSample>>(last)).AverageLuminance;
        }

        Assert.InRange(Measure(0, dark: false), 0.0, 0.02);
        Assert.True(Measure(24, dark: false) > 0.25);
        Assert.InRange(Measure(24, dark: true), 0.0, 0.05);
        fixture.AssertNoDebugLayerErrors();
    }

    [Fact]
    public void Luminance_IsAboutOneOverWhiteAndZeroOverBlack_WithoutStalling()
    {
        var content = ImageFrameBuffer.Create(400, Height, PixelFormatKind.Bgra8Premultiplied);
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < 400; x++)
            {
                content.GetPixel(x, y)[..3].Fill((byte)(x < 200 ? 255 : 0));
                content.GetPixel(x, y)[3] = 255;
            }
        }

        using var renderer = CreateRenderer(content);
        var received = new List<IReadOnlyList<GlassLuminanceSample>>();
        var thread = Environment.CurrentManagedThreadId;
        renderer.GlassLuminanceSampled += (_, samples) =>
        {
            Assert.Equal(thread, Environment.CurrentManagedThreadId); // delivered on the render thread
            received.Add(samples);
        };
        renderer.SetGlassScene(Scene(capsules:
        [
            new GlassCapsule(7, new RectD(20, 10, 80, 32), 16, GlassCapsuleKind.Toolbar),
            new GlassCapsule(9, new RectD(300, 10, 80, 32), 16, GlassCapsuleKind.Toolbar),
        ]));

        renderer.RenderFrame();
        Assert.Empty(received); // the readback of a frame is never waited for in that frame
        for (var i = 0; i < 4 && received.Count == 0; i++)
        {
            renderer.RenderFrame();
        }

        renderer.WaitForIdle();
        Assert.False(renderer.PollGlassLuminance()); // drains the last frame's readback without rendering
        var last = received[^1];
        Assert.Equal([7, 9], last.Select(static s => s.CapsuleId));
        Assert.InRange(last[0].AverageLuminance, 0.98, 1.02);
        Assert.InRange(last[1].AverageLuminance, 0.0, 0.02);

        var count = received.Count;
        renderer.RenderFrame();
        renderer.WaitForIdle();
        renderer.PollGlassLuminance();
        Assert.Equal(count, received.Count); // unchanged values are not re-raised
        fixture.AssertNoDebugLayerErrors();
    }

    [Fact]
    public void ScrollEdgeBand_IsAbsentAtOffsetZeroAndPresentAt24Dips()
    {
        var content = Checkerboard(Width, Height, 4);
        using var baseline = CreateRenderer(content);
        var reference = baseline.ReadbackCanvas();
        using var renderer = CreateRenderer(content);

        renderer.SetGlassScene(Scene(scroll: 0));
        Assert.Equal(reference.Pixels, renderer.ReadbackCanvas().Pixels);

        renderer.SetGlassScene(Scene(scroll: 12));
        var half = renderer.ReadbackCanvas();
        renderer.SetGlassScene(Scene(scroll: 24));
        var full = renderer.ReadbackCanvas();

        var halfStd = LumaStdDev(half, 0, 4, Width, 16);
        var fullStd = LumaStdDev(full, 0, 4, Width, 16);
        var sharpStd = LumaStdDev(reference, 0, 4, Width, 16);
        Assert.True(fullStd < 0.35 * sharpStd, $"Band at 24 DIP: std {fullStd} vs content {sharpStd}.");
        Assert.True(halfStd > fullStd && halfStd < sharpStd, $"Band at 12 DIP ({halfStd}) is not between 0 and 24 DIP.");
        for (var y = 52 + 12 + 1; y < Height; y++)
        {
            Assert.True(full.GetRow(y).SequenceEqual(reference.GetRow(y)), $"Row {y} below the band changed.");
        }

        fixture.AssertNoDebugLayerErrors();
    }

    [Fact]
    public void AccentFilledCapsule_InteriorIsTheAccentColour()
    {
        using var renderer = CreateRenderer(Checkerboard(Width, Height, 4));
        var accent = new ColorRgba(0x20, 0x80, 0xE0, 0xFF);
        renderer.GlassAccentColor = accent;
        renderer.SetGlassScene(Scene(capsules: Capsule with { IsAccentFilled = true }));

        var canvas = renderer.ReadbackCanvas();

        foreach (var (x, y) in new[] { (160, 30), (130, 25), (190, 35) })
        {
            Canvas.AssertPixel(canvas, x, y, Canvas.Linear(accent));
        }

        Assert.True(Luma(Canvas.Pixel(canvas, 160, 10)) > Luma(Canvas.Linear(accent)) + 0.04); // still a glass rim
        fixture.AssertNoDebugLayerErrors();
    }

    [Fact]
    public void AccentFilledCapsule_SceneAccentColourTakesPrecedence()
    {
        using var renderer = CreateRenderer(Checkerboard(Width, Height, 4));
        var sceneAccent = new ColorRgba(0xE0, 0x40, 0x20, 0xFF);
        renderer.GlassAccentColor = new ColorRgba(0x20, 0x80, 0xE0, 0xFF);
        renderer.SetGlassScene(Scene(capsules: Capsule with { IsAccentFilled = true }) with { AccentColor = sceneAccent });

        Canvas.AssertPixel(renderer.ReadbackCanvas(), 160, 30, Canvas.Linear(sceneAccent));
        fixture.AssertNoDebugLayerErrors();
    }

    [Fact]
    public void Capsules_FollowTheCompositionScaleAcrossResizes()
    {
        var content = Checkerboard(480, 180, 4);
        using var baseline = CreateRenderer(content, 1.5f);
        var reference = baseline.ReadbackCanvas();
        using var renderer = CreateRenderer(Checkerboard(Width, Height, 4));
        renderer.SetGlassScene(Scene(scroll: 30, capsules: Capsule));
        renderer.RenderFrame();

        // Grow and change DPI with the scene active: the DIP capsule (80..240, 10..50) lands on pixels (120..360, 15..75).
        renderer.Resize(480, 180, 1.5f, 1.5f);
        renderer.SetScene(Canvas.Scene(Canvas.Tile(content, new RectD(0, 0, 480, 180))));
        var canvas = renderer.ReadbackCanvas();

        Assert.True(LumaStdDev(canvas, 150, 33, 330, 57) < 0.25 * LumaStdDev(reference, 150, 33, 330, 57));
        Assert.True(canvas.GetRow(179).SequenceEqual(reference.GetRow(179))); // below band, fade and capsule: untouched
        Assert.Equal(new GlassRect(0, 0, 480, 180), renderer.GlassPass!.LastPlan.Region with { Y1 = 180 });

        // Shrink with the scene still active.
        renderer.Resize(200, 70, 1f, 1f);
        renderer.RenderFrame();
        var small = renderer.ReadbackCanvas();
        Assert.Equal((200, 70), (small.Width, small.Height));
        fixture.AssertNoDebugLayerErrors();
    }

    [Theory]
    [InlineData(CanvasOutputMode.ScRgbFp16)]
    [InlineData(CanvasOutputMode.Sdr8)]
    public void Glass_IsInThePresentedFrameInBothOutputModes(CanvasOutputMode mode)
    {
        var content = Checkerboard(Width, Height, 4);
        using var baseline = CreateRenderer(content, mode: mode);
        using var renderer = CreateRenderer(content, mode: mode);
        if (renderer.OutputMode != mode)
        {
            Assert.Skip($"The {mode} output is unavailable here ({renderer.SwapChainError}).");
        }

        renderer.SetHdrState(new HdrPresentationState(mode == CanvasOutputMode.ScRgbFp16 ? 2.0 : 1.0, 80, mode == CanvasOutputMode.ScRgbFp16));
        baseline.SetHdrState(renderer.HdrState);
        renderer.SetGlassScene(Scene(capsules: Capsule));

        var presented = renderer.ReadbackPresentedFrame();
        var reference = baseline.ReadbackPresentedFrame();

        Assert.False(presented.GetRow(25).SequenceEqual(reference.GetRow(25)));
        Assert.True(presented.GetRow(100).SequenceEqual(reference.GetRow(100)));
        fixture.AssertNoDebugLayerErrors();
    }

    [Fact]
    public void Layout_RestrictsThePyramidAndMapsIntensityToBlurDepth()
    {
        var plan = new GlassFramePlan();
        Assert.False(GlassLayout.TryPlan(Scene(enabled: false, capsules: Capsule), 1000, 800, 1f, 1f, 52, plan));
        Assert.False(GlassLayout.TryPlan(Scene(), 1000, 800, 1f, 1f, 52, plan));

        Assert.True(GlassLayout.TryPlan(Scene(capsules: Capsule), 1000, 800, 1f, 1f, 52, plan));
        Assert.Equal(0, plan.Region.Y0);
        Assert.True(plan.Region.Height < 200, $"The pyramid covers {plan.Region} instead of the capsule neighbourhood.");
        Assert.Equal(0, plan.Region.X0 % (1 << plan.DownLevels));

        var capsules = Enumerable.Range(0, 70).Select(i => new GlassCapsule(i, new RectD(i * 10, 5, 8, 8), 4, GlassCapsuleKind.MarkupPill)).ToArray();
        Assert.True(GlassLayout.TryPlan(Scene(capsules: capsules), 2000, 800, 2f, 2f, 104, plan));
        Assert.Equal(GlassLayout.MaxCapsules, plan.Capsules.Count);
        Assert.Equal(new GlassCapsuleGeometry(3, 60, 10, 76, 26, 8, 4, 1, false), plan.Capsules[3]);

        Assert.True(GlassLayout.BlurDepth(0, 1) > GlassLayout.BlurDepth(0.5, 1));
        Assert.True(GlassLayout.BlurDepth(0.5, 1) > GlassLayout.BlurDepth(1, 1));
        Assert.Equal(GlassLayout.BlurDepth(0, 1) + 1, GlassLayout.BlurDepth(0, 2), 9); // one level deeper per DPI doubling
        Assert.Equal(1.0, GlassLayout.BlurDepth(1, 0.5), 9);
    }

    // ---------------------------------------------------------------- fixtures and measurements

    private static ImageFrameBuffer Checkerboard(int width, int height, int cell)
    {
        var buffer = ImageFrameBuffer.Create(width, height, PixelFormatKind.Bgra8Premultiplied);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var pixel = buffer.GetPixel(x, y);
                pixel[..3].Fill((byte)((((x / cell) + (y / cell)) & 1) == 0 ? 255 : 0));
                pixel[3] = 255;
            }
        }

        return buffer;
    }

    private static float Luma(Vector4 c) => (0.2126f * c.X) + (0.7152f * c.Y) + (0.0722f * c.Z);

    private static double LumaStdDev(ImageFrameBuffer canvas, int x0, int y0, int x1, int y1)
    {
        double sum = 0, sumSquares = 0;
        var n = 0;
        for (var y = y0; y < y1; y++)
        {
            for (var x = x0; x < x1; x++)
            {
                var l = Luma(PixelAny(canvas, x, y));
                sum += l;
                sumSquares += l * l;
                n++;
            }
        }

        var mean = sum / n;
        return Math.Sqrt(Math.Max(0, (sumSquares / n) - (mean * mean)));
    }

    /// <summary>Reads a pixel of an FP16 canvas or of an 8-bit presented frame (sRGB bytes are compared as-is).</summary>
    private static Vector4 PixelAny(ImageFrameBuffer image, int x, int y)
    {
        if (image.Format == PixelFormatKind.Rgba16Float)
        {
            return Canvas.Pixel(image, x, y);
        }

        var p = image.GetPixel(x, y);
        return new Vector4(p[2] / 255f, p[1] / 255f, p[0] / 255f, p[3] / 255f);
    }

    /// <summary>The sub-pixel x where the row's luma first crosses halfway between its minimum and maximum over [x0, x1).</summary>
    private static double Crossing(ImageFrameBuffer canvas, int y, int x0, int x1)
    {
        var values = Enumerable.Range(x0, x1 - x0).Select(x => (double)Luma(Canvas.Pixel(canvas, x, y))).ToArray();
        var half = 0.5 * (values.Min() + values.Max());
        for (var i = 1; i < values.Length; i++)
        {
            if (values[i - 1] < half && values[i] >= half)
            {
                return x0 + (i - 1) + 0.5 + ((half - values[i - 1]) / (values[i] - values[i - 1]));
            }
        }

        return double.NaN;
    }
}
