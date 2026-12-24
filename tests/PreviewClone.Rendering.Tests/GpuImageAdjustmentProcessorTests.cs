using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;

namespace PreviewClone.Rendering.Tests;

/// <summary>The GPU bake and histogram against the Core CPU references, and bake == live preview.</summary>
[Collection(GpuCollection.Name)]
public sealed class GpuImageAdjustmentProcessorTests(WarpDeviceFixture fixture)
{
    private static readonly GpuAdjustmentStack BakeStack = new()
    {
        Exposure = 0.3f, Contrast = 0.25f, Highlights = -0.3f, Shadows = 0.4f, Saturation = 0.2f, Temperature = 0.3f,
        Sepia = 0.1f, Sharpness = 0.6f, LevelsBlack = 0.02f, LevelsGamma = 1.2f,
    };

    private GpuImageAdjustmentProcessor CreateProcessor() => new(fixture.RequireProvider());

    [Fact]
    public void Bake_AcrossBlockBoundaries_MatchesCpuProcessorIncludingSharpenAndGainMap()
    {
        using var processor = CreateProcessor();
        // 1030 px wide: two blocks horizontally, so the sharpening apron and the gain-map positions cross a block seam.
        var source = ColorTestSupport.Palette(GpuImageAdjustmentProcessor.BlockSize + 6, 5, seed: 13);
        var gainMap = new GainMapImage(
            ColorTestSupport.Gray(258, 2, (x, y) => (byte)((x * 7) + (y * 90))),
            new GainMapMetadata(new GainMapChannel(-0.5, 2.5, 1.5), 0, 2));
        var expected = new CpuImageAdjustmentProcessor().Apply(source, BakeStack, gainMap, 3.0, TestContext.Current.CancellationToken);

        var actual = processor.Apply(source, BakeStack, gainMap, 3.0, TestContext.Current.CancellationToken);

        Assert.True(processor.LastOperationUsedGpu);
        Assert.Equal(PixelFormatKind.Rgba16Float, actual.Format); // 8-bit source + applied gain map -> FP16 (CPU rule)
        ColorTestSupport.AssertHalfImagesEqual(expected, actual, context: "bake");
        fixture.AssertNoDebugLayerErrors();
    }

    [Fact]
    public void Bake_FollowsTheCpuOutputFormatRules()
    {
        using var processor = CreateProcessor();
        var gray = ColorTestSupport.Gray(9, 7, (x, y) => (byte)(x * 25 + y));
        var bgra = ColorTestSupport.Palette(9, 7, seed: 2, format: PixelFormatKind.Bgra8Premultiplied, randomAlpha: true);
        var stack = new GpuAdjustmentStack { Exposure = 0.5f, Contrast = -0.3f };
        var cpu = new CpuImageAdjustmentProcessor();

        var identity = processor.Apply(bgra, GpuAdjustmentStack.Identity, null, 1.0, TestContext.Current.CancellationToken);
        var grayOut = processor.Apply(gray, stack, null, 1.0, TestContext.Current.CancellationToken);
        var bgraOut = processor.Apply(bgra, stack, null, 1.0, TestContext.Current.CancellationToken);

        Assert.True(identity.ContentEquals(bgra) && !ReferenceEquals(identity, bgra));
        Assert.Equal(PixelFormatKind.Bgra8Straight, grayOut.Format);
        Assert.Equal(PixelFormatKind.Bgra8Premultiplied, bgraOut.Format);
        AssertBytesNear(cpu.Apply(gray, stack, null, 1.0, TestContext.Current.CancellationToken), grayOut);
        AssertBytesNear(cpu.Apply(bgra, stack, null, 1.0, TestContext.Current.CancellationToken), bgraOut);
        Assert.Throws<ArgumentOutOfRangeException>(() => processor.Apply(bgra, stack, null, 0.5, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void BakeEqualsPreview_ForAdjustmentsAndGainMapAtTheSameHeadroom()
    {
        using var processor = CreateProcessor();
        using var renderer = new D3D12CanvasRenderer(fixture.RequireProvider(), new D3D12CanvasRendererOptions { PresentSyncInterval = 0 });
        renderer.Resize(1, 1, 1f, 1f);
        if (renderer.OutputMode != CanvasOutputMode.ScRgbFp16)
        {
            Assert.Skip($"The FP16 scRGB swap chain is unavailable here ({renderer.SwapChainError}).");
        }

        var source = ColorTestSupport.Palette(32, 24, seed: 17);
        var gainMap = new GainMapImage(ColorTestSupport.Gray(16, 12, (x, y) => (byte)(x * 15 + y * 3)), new GainMapMetadata(new GainMapChannel(0, 2), 0, 2));
        renderer.SetHdrState(new HdrPresentationState(2.0, 80, true));

        var preview = ColorTestSupport.RenderTile(renderer, ColorTestSupport.Layer(source) with { Adjustments = BakeStack, GainMap = gainMap });
        var baked = processor.Apply(source, BakeStack, gainMap, 2.0, TestContext.Current.CancellationToken);

        ColorTestSupport.AssertHalfImagesEqual(baked, preview, context: "preview vs bake");
        fixture.AssertNoDebugLayerErrors();
    }

    public static TheoryData<PixelFormatKind> HistogramFormats => new()
    {
        PixelFormatKind.Bgra8Straight, PixelFormatKind.Bgra8Premultiplied, PixelFormatKind.Gray8, PixelFormatKind.Rgba16Float,
    };

    [Theory]
    [MemberData(nameof(HistogramFormats))]
    public void Histogram_MatchesCpuHistogram(PixelFormatKind format)
    {
        using var processor = CreateProcessor();
        const int width = GpuImageAdjustmentProcessor.BlockSize + 30; // crosses a block boundary
        var source = format switch
        {
            PixelFormatKind.Gray8 => ColorTestSupport.Gray(width, 9, (x, y) => (byte)((x * 31) ^ (y * 17))),
            PixelFormatKind.Rgba16Float => ColorTestSupport.HalfImage(width, 9, maxValue: 2.5f, randomAlpha: true),
            _ => ColorTestSupport.Palette(width, 9, seed: 23, format, randomAlpha: true),
        };
        var expected = ImageHistogram.Compute(source, TestContext.Current.CancellationToken);

        var actual = processor.ComputeHistogram(source, TestContext.Current.CancellationToken);

        Assert.True(processor.LastOperationUsedGpu);
        Assert.Equal(expected.PixelCount, actual.PixelCount);
        Assert.Equal(expected.Red, actual.Red);
        Assert.Equal(expected.Green, actual.Green);
        Assert.Equal(expected.Blue, actual.Blue);
        Assert.Equal((expected.RedAboveOne, expected.GreenAboveOne, expected.BlueAboveOne), (actual.RedAboveOne, actual.GreenAboveOne, actual.BlueAboveOne));
        // Luminance is a float32 weighted sum on the GPU and a double on the CPU: allow pixels within an ulp of a bin edge to move.
        var moved = expected.Luminance.Zip(actual.Luminance, static (e, a) => Math.Abs(e - a)).Sum();
        Assert.True(moved <= Math.Max(2, expected.PixelCount / 1000), $"{moved} luminance counts differ.");
        Assert.InRange(actual.LuminanceAboveOne, expected.LuminanceAboveOne - 2, expected.LuminanceAboveOne + 2);
        Assert.Equal(expected.SuggestLevels(), processor.AutoLevels(actual));
        fixture.AssertNoDebugLayerErrors();
    }

    private static void AssertBytesNear(ImageFrameBuffer expected, ImageFrameBuffer actual)
    {
        Assert.Equal((expected.Width, expected.Height, expected.Format), (actual.Width, actual.Height, actual.Format));
        for (var y = 0; y < expected.Height; y++)
        {
            var e = expected.GetRowReadOnly(y);
            var a = actual.GetRowReadOnly(y);
            for (var i = 0; i < expected.RowBytes; i++)
            {
                Assert.True(Math.Abs(e[i] - a[i]) <= 1, $"Byte {i} of row {y}: {a[i]} vs CPU {e[i]}.");
            }
        }
    }
}
