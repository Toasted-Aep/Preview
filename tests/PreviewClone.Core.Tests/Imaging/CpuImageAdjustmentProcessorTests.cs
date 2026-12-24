using System.Runtime.InteropServices;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Tests.Imaging;

public sealed class CpuImageAdjustmentProcessorTests
{
    private readonly CpuImageAdjustmentProcessor _processor = new();

    [Fact]
    public async Task Identity_ReturnsExactCopyInSourceFormat()
    {
        var source = ImageFrameBuffer.CreateFilled(4, 3, 10, 120, 240, 255, PixelFormatKind.Bgra8Straight);
        var result = await _processor.ApplyAsync(source, GpuAdjustmentStack.Identity, null, 1.0, TestSupport.Ct);
        Assert.NotSame(source, result);
        Assert.True(source.ContentEquals(result));
    }

    [Fact]
    public async Task FloatSource_KeepsValuesAboveOne()
    {
        var source = Float32(new float[] { 0.75f, 0.5f, 2.0f, 1f });
        var result = await _processor.ApplyAsync(source, new GpuAdjustmentStack { Exposure = 1 }, null, 1.0, TestSupport.Ct);
        Assert.Equal(PixelFormatKind.Rgba32Float, result.Format);
        var px = MemoryMarshal.Cast<byte, float>(result.GetPixel(0, 0));
        TestSupport.Near(1.5, px[0], 1e-6);
        TestSupport.Near(4.0, px[2], 1e-6);
    }

    [Fact]
    public async Task GainMap_ProducesHdrFp16AtHighHeadroom_AndSdrCopyAtHeadroomOne()
    {
        var source = ImageFrameBuffer.CreateFilled(2, 2, 255, 255, 255, 255);
        var map = ImageFrameBuffer.Create(1, 1, PixelFormatKind.Gray8);
        map.Pixels[0] = 255;
        var gainMap = new GainMapImage(map, new GainMapMetadata(new GainMapChannel(0, 2), 0, 2));

        var hdr = await _processor.ApplyAsync(source, GpuAdjustmentStack.Identity, gainMap, 4.0, TestSupport.Ct);
        Assert.Equal(PixelFormatKind.Rgba16Float, hdr.Format);
        var px = MemoryMarshal.Cast<byte, Half>(hdr.GetPixel(1, 1));
        TestSupport.Near(((1 + GainMapChannel.DefaultOffset) * 4) - GainMapChannel.DefaultOffset, (double)px[0], 0.01);

        var sdr = await _processor.ApplyAsync(source, GpuAdjustmentStack.Identity, gainMap, 1.0, TestSupport.Ct);
        Assert.True(source.ContentEquals(sdr));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _processor.ApplyAsync(source, GpuAdjustmentStack.Identity, gainMap, 0.5, TestSupport.Ct));
    }

    [Fact]
    public async Task Sharpness_OvershootsAtAnEdge()
    {
        var source = ImageFrameBuffer.Create(6, 3, PixelFormatKind.Bgra8Straight);
        for (var y = 0; y < 3; y++)
        {
            for (var x = 0; x < 6; x++)
            {
                var v = (byte)(x < 3 ? 60 : 180);
                source.GetPixel(x, y).Fill(v);
                source.GetPixel(x, y)[3] = 255;
            }
        }

        var result = await _processor.ApplyAsync(source, new GpuAdjustmentStack { Sharpness = 1 }, null, 1.0, TestSupport.Ct);
        Assert.True(result.GetPixel(3, 1)[0] > 180);
        Assert.True(result.GetPixel(2, 1)[0] < 60);
        Assert.Equal(180, result.GetPixel(5, 1)[0]);
    }

    [Fact]
    public async Task Gray8Source_WithColourAdjustment_BecomesBgra8()
    {
        var source = ImageFrameBuffer.Create(2, 2, PixelFormatKind.Gray8);
        source.Pixels.AsSpan().Fill(128);
        var result = await _processor.ApplyAsync(source, new GpuAdjustmentStack { Temperature = 1 }, null, 1.0, TestSupport.Ct);
        Assert.Equal(PixelFormatKind.Bgra8Straight, result.Format);
        var px = result.GetPixel(0, 0);
        Assert.True(px[2] > px[0], "warm: red above blue");
    }

    [Fact]
    public async Task Histogram_CountsBinsSkipsTransparentAndCountsHdr()
    {
        var source = ImageFrameBuffer.Create(2, 2, PixelFormatKind.Bgra8Straight);
        source.GetPixel(0, 0).CopyFrom(10, 20, 30, 255);
        source.GetPixel(1, 0).CopyFrom(10, 20, 30, 255);
        source.GetPixel(0, 1).CopyFrom(255, 255, 255, 255);
        source.GetPixel(1, 1).CopyFrom(99, 99, 99, 0);

        var histogram = await _processor.ComputeHistogramAsync(source, TestSupport.Ct);
        Assert.Equal(3, histogram.PixelCount);
        Assert.Equal(2, histogram.Red[30]);
        Assert.Equal(2, histogram.Blue[10]);
        Assert.Equal(1, histogram.Luminance[255]);
        Assert.Equal(0, histogram.LuminanceAboveOne);

        var hdr = ImageHistogram.Compute(Float32(new float[] { 2f, 0.5f, 0.5f, 1f }), TestSupport.Ct);
        Assert.Equal(1, hdr.RedAboveOne);
        Assert.Equal(1, hdr.Red[255]);
        Assert.Equal(0, hdr.GreenAboveOne);
    }

    [Fact]
    public void AutoLevels_UsesHalfPercentPercentiles_AndIdentityForFlatImages()
    {
        var bins = new long[256];
        for (var i = 50; i <= 200; i++)
        {
            bins[i] = 100;
        }

        var spread = new ImageHistogram(bins, bins, bins, bins);
        var levels = _processor.AutoLevels(spread);
        TestSupport.Near(50 / 255.0, levels.Black, 0.005);
        TestSupport.Near(200 / 255.0, levels.White, 0.005);
        TestSupport.Near(1.0, levels.Gamma, 0.05);
        var stack = levels.ApplyTo(GpuAdjustmentStack.Identity);
        Assert.Equal(levels.White, stack.LevelsWhite);

        var flat = new long[256];
        flat[128] = 1000;
        Assert.Equal(LevelsSuggestion.Identity, new ImageHistogram(flat, flat, flat, flat).SuggestLevels());
        Assert.Throws<ArgumentOutOfRangeException>(() => new LevelsSuggestion(0.5f, 1f, 0.4f));
        Assert.Throws<ArgumentException>(() => new ImageHistogram(new long[3], bins, bins, bins));
    }

    [Fact]
    public async Task Apply_HonoursCancellation()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var source = ImageFrameBuffer.CreateFilled(64, 64, 1, 2, 3, 255);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _processor.ApplyAsync(source, new GpuAdjustmentStack { Exposure = 1 }, null, 1.0, cts.Token));
    }

    private static ImageFrameBuffer Float32(float[] rgba)
    {
        var buffer = ImageFrameBuffer.Create(1, 1, PixelFormatKind.Rgba32Float);
        MemoryMarshal.AsBytes(rgba.AsSpan()).CopyTo(buffer.Pixels);
        return buffer;
    }
}

internal static class PixelSpanExtensions
{
    public static void CopyFrom(this Span<byte> pixel, byte b, byte g, byte r, byte a)
    {
        pixel[0] = b;
        pixel[1] = g;
        pixel[2] = r;
        pixel[3] = a;
    }
}
