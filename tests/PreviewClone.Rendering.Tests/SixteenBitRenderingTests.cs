using System.Runtime.InteropServices;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;

namespace PreviewClone.Rendering.Tests;

/// <summary>16-bit integer images (16-bit PNG and TIFF) on the GPU: bake, histogram and canvas against the CPU references.</summary>
[Collection(GpuCollection.Name)]
public sealed class SixteenBitRenderingTests(WarpDeviceFixture fixture)
{
    private static readonly GpuAdjustmentStack Stack = new()
    {
        Exposure = -0.4f, Contrast = 0.2f, Shadows = 0.3f, Saturation = 0.2f, Temperature = 0.2f, Sharpness = 0.5f, LevelsGamma = 1.1f,
    };

    public static TheoryData<PixelFormatKind> Formats => new() { PixelFormatKind.Rgba16Straight, PixelFormatKind.Gray16 };

    [Theory]
    [MemberData(nameof(Formats))]
    public void Bake_KeepsSixteenBits_AndMatchesTheCpu(PixelFormatKind format)
    {
        using var processor = new GpuImageAdjustmentProcessor(fixture.RequireProvider());
        var source = Image(format, GpuImageAdjustmentProcessor.BlockSize + 6, 9);
        var expected = new CpuImageAdjustmentProcessor().Apply(source, Stack, null, 1.0, TestContext.Current.CancellationToken);

        var actual = processor.Apply(source, Stack, null, 1.0, TestContext.Current.CancellationToken);

        Assert.True(processor.LastOperationUsedGpu);
        Assert.Equal((PixelFormatKind.Rgba16Straight, PixelFormatKind.Rgba16Straight), (expected.Format, actual.Format));
        var e = Values(expected);
        var a = Values(actual);
        for (var i = 0; i < e.Length; i++)
        {
            // An 8-bit step is 257. Single-precision shader math may land a few 16-bit steps away in the deepest shadows.
            Assert.InRange(a[i] - e[i], -8, 8);
        }

        // Sharpening this noisy picture clips many pixels, but the others keep far more than 256 levels.
        var levels = a.Where((_, i) => i % 4 == 0).Distinct().Count();
        Assert.True(levels > 1024, $"{levels} levels");
        fixture.AssertNoDebugLayerErrors();
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void Histogram_MatchesTheCpu(PixelFormatKind format)
    {
        using var processor = new GpuImageAdjustmentProcessor(fixture.RequireProvider());
        var source = Image(format, GpuImageAdjustmentProcessor.BlockSize + 30, 9);
        var expected = ImageHistogram.Compute(source, TestContext.Current.CancellationToken);

        var actual = processor.ComputeHistogram(source, TestContext.Current.CancellationToken);

        Assert.True(processor.LastOperationUsedGpu);
        Assert.Equal(expected.PixelCount, actual.PixelCount);
        Assert.Equal(expected.Red, actual.Red);
        Assert.Equal(expected.Green, actual.Green);
        Assert.Equal(expected.Blue, actual.Blue);
        Assert.Equal((0L, 0L), (actual.RedAboveOne, actual.LuminanceAboveOne));
        fixture.AssertNoDebugLayerErrors();
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void Canvas_ShowsTheSamePictureAsItsEightBitRendition(PixelFormatKind format)
    {
        using var renderer = new D3D12CanvasRenderer(fixture.RequireProvider(), new D3D12CanvasRendererOptions { PresentSyncInterval = 0 });
        var source = Image(format, 64, 40, opaque: true);

        var wide = ColorTestSupport.RenderTile(renderer, ColorTestSupport.Layer(source));
        var narrow = ColorTestSupport.RenderTile(renderer, ColorTestSupport.Layer(SixteenBitPixels.ToEightBit(source)));

        var values = Values(SixteenBitPixels.ToRgba(source));
        for (var y = 0; y < 40; y++)
        {
            for (var x = 0; x < 64; x++)
            {
                var (r, g, b, a) = ColorTestSupport.HalfAt(wide, x, y);
                var (nr, ng, nb, _) = ColorTestSupport.HalfAt(narrow, x, y);
                Assert.Equal(1.0, a);
                var p = ((y * 64) + x) * 4;
                Assert.InRange(ColorSpaces.LinearToSrgb(r) - (values[p] / 65535.0), -0.0006, 0.0006);
                Assert.InRange(ColorSpaces.LinearToSrgb(r) - ColorSpaces.LinearToSrgb(nr), -0.0026, 0.0026);
                Assert.InRange(ColorSpaces.LinearToSrgb(g) - ColorSpaces.LinearToSrgb(ng), -0.0026, 0.0026);
                Assert.InRange(ColorSpaces.LinearToSrgb(b) - ColorSpaces.LinearToSrgb(nb), -0.0026, 0.0026);
            }
        }

        fixture.AssertNoDebugLayerErrors();
    }

    [Fact]
    public void LivePreview_EqualsTheBake()
    {
        using var processor = new GpuImageAdjustmentProcessor(fixture.RequireProvider());
        using var renderer = new D3D12CanvasRenderer(fixture.RequireProvider(), new D3D12CanvasRendererOptions { PresentSyncInterval = 0 });
        var source = Image(PixelFormatKind.Rgba16Straight, 48, 32, opaque: true);

        var preview = ColorTestSupport.RenderTile(renderer, ColorTestSupport.Layer(source) with { Adjustments = Stack });
        var baked = Values(processor.Apply(source, Stack, null, 1.0, TestContext.Current.CancellationToken));

        for (var y = 0; y < 32; y++)
        {
            for (var x = 0; x < 48; x++)
            {
                var (r, g, b, _) = ColorTestSupport.HalfAt(preview, x, y);
                var p = ((y * 48) + x) * 4;
                Assert.InRange(ColorSpaces.LinearToSrgb(Math.Clamp(r, 0, 1)) - (baked[p] / 65535.0), -0.002, 0.002);
                Assert.InRange(ColorSpaces.LinearToSrgb(Math.Clamp(g, 0, 1)) - (baked[p + 1] / 65535.0), -0.002, 0.002);
                Assert.InRange(ColorSpaces.LinearToSrgb(Math.Clamp(b, 0, 1)) - (baked[p + 2] / 65535.0), -0.002, 0.002);
            }
        }

        fixture.AssertNoDebugLayerErrors();
    }

    private static ImageFrameBuffer Image(PixelFormatKind format, int width, int height, bool opaque = false)
    {
        var frame = ImageFrameBuffer.Create(width, height, format);
        var values = MemoryMarshal.Cast<byte, ushort>(frame.Pixels.AsSpan());
        for (var i = 0; i < width * height; i++)
        {
            if (format == PixelFormatKind.Gray16)
            {
                values[i] = (ushort)(i * 7919);
                continue;
            }

            values[i * 4] = (ushort)(i * 7919);
            values[(i * 4) + 1] = (ushort)(i * 104729);
            values[(i * 4) + 2] = (ushort)(65535 - (i * 13));
            values[(i * 4) + 3] = opaque ? ushort.MaxValue : (ushort)(i * 31);
        }

        return frame;
    }

    private static ushort[] Values(ImageFrameBuffer frame) => MemoryMarshal.Cast<byte, ushort>(frame.Pixels.AsSpan()).ToArray();
}
