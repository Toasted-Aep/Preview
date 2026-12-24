using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;

namespace PreviewClone.Rendering.Tests;

/// <summary>WARP readbacks of the Milestone 2 per-tile colour pipeline against the Core CPU references.</summary>
[Collection(GpuCollection.Name)]
public sealed class ColorPipelineTests(WarpDeviceFixture fixture)
{
    private D3D12CanvasRenderer CreateRenderer(CanvasOutputMode mode = CanvasOutputMode.ScRgbFp16)
        => new(fixture.RequireProvider(), new D3D12CanvasRendererOptions { OutputMode = mode, PresentSyncInterval = 0 });

    [Fact]
    public void DarkAppearance_WithoutMask_MatchesCpuOklchMapping()
    {
        using var renderer = CreateRenderer();
        var tile = ColorTestSupport.Palette(16, 8);
        var parameters = DarkAppearanceParameters.Default;

        var canvas = ColorTestSupport.RenderTile(renderer, ColorTestSupport.Layer(tile) with { DarkAppearance = parameters });

        for (var y = 0; y < tile.Height; y++)
        {
            for (var x = 0; x < tile.Width; x++)
            {
                var expected = DarkAppearanceMath.Map(ColorTestSupport.LinearAt(tile, x, y), parameters);
                ColorTestSupport.AssertHalf(canvas, x, y, expected, context: "dark");
            }
        }

        // White paper lands exactly on the dark paper colour (#1E1E1E).
        var paper = ColorSpaces.ToLinear(DarkAppearanceParameters.DefaultPaperColor);
        ColorTestSupport.AssertHalf(canvas, 1, 0, paper, tolerance: 2e-3, context: "paper");
        Assert.Equal(1, renderer.Statistics.LastFrameColorPipelineDraws);
        fixture.AssertNoDebugLayerErrors();
    }

    [Fact]
    public void DarkAppearance_PhotoMask_MixesOriginalAndMappedInLinearLight()
    {
        using var renderer = CreateRenderer();
        var tile = ColorTestSupport.Palette(12, 6, seed: 3);
        var mask = ColorTestSupport.Gray(12, 6, (x, _) => (byte)(x < 4 ? 0 : x < 8 ? 128 : 255));
        var parameters = DarkAppearanceParameters.Default with { ChromaScale = 0.8 };

        var canvas = ColorTestSupport.RenderTile(renderer, ColorTestSupport.Layer(tile) with { DarkAppearance = parameters, PhotoMask = mask });

        for (var y = 0; y < tile.Height; y++)
        {
            for (var x = 0; x < tile.Width; x++)
            {
                var original = ColorTestSupport.LinearAt(tile, x, y);
                var m = mask.GetPixel(x, y)[0] / 255.0;
                var expected = (DarkAppearanceMath.Map(original, parameters) * (1 - m)) + (original * m);
                ColorTestSupport.AssertHalf(canvas, x, y, expected, context: $"mask {m:F2}");
            }
        }

        fixture.AssertNoDebugLayerErrors();
    }

    public static TheoryData<string> AdjustmentNames => new()
    {
        "Exposure", "Contrast", "ContrastNegative", "Highlights", "Shadows", "Saturation", "Temperature", "Tint", "Sepia",
        "Levels", "LevelsBlackWhite", "Sharpness", "Everything",
    };

    [Theory]
    [MemberData(nameof(AdjustmentNames))]
    public void EachAdjustment_MatchesCpuReferenceInLinearFp16(string name)
    {
        using var renderer = CreateRenderer();
        var stack = Stack(name);
        var tile = ColorTestSupport.HalfImage(12, 10, maxValue: 1.6f, seed: name.Length);
        var expected = new CpuImageAdjustmentProcessor().Apply(tile, stack, null, 1.0, TestContext.Current.CancellationToken);

        var canvas = ColorTestSupport.RenderTile(renderer, ColorTestSupport.Layer(tile) with { Adjustments = stack });

        ColorTestSupport.AssertHalfImagesEqual(expected, canvas, context: name);
        fixture.AssertNoDebugLayerErrors();
    }

    [Fact]
    public void Adjustments_OnTranslucentBgra8Tiles_DecodeLikeTheCpuAndKeepAlpha()
    {
        using var renderer = CreateRenderer();
        var tile = ColorTestSupport.Palette(10, 6, seed: 5, PixelFormatKind.Bgra8Premultiplied, randomAlpha: true);
        var stack = new GpuAdjustmentStack { Exposure = 0.7f, Saturation = 0.4f };
        renderer.SetBackdropColor(PreviewClone.Core.Abstractions.Annotations.ColorRgba.Transparent);

        var canvas = ColorTestSupport.RenderTile(renderer, ColorTestSupport.Layer(tile) with { Adjustments = stack });

        for (var y = 0; y < tile.Height; y++)
        {
            for (var x = 0; x < tile.Width; x++)
            {
                var p = tile.GetPixel(x, y);
                var a = p[3] / 255.0;
                var straight = a > 0
                    ? new LinearRgb(
                        ColorSpaces.SrgbToLinear(Math.Min(1, p[2] / (double)p[3])),
                        ColorSpaces.SrgbToLinear(Math.Min(1, p[1] / (double)p[3])),
                        ColorSpaces.SrgbToLinear(Math.Min(1, p[0] / (double)p[3])))
                    : LinearRgb.Black;
                var expected = AdjustmentMath.ApplyPointOperations(straight, stack) * a;
                ColorTestSupport.AssertHalf(canvas, x, y, expected, a, context: "bgra8");
            }
        }
    }

    [Theory]
    [InlineData(1.0, 0.0)]
    [InlineData(2.0, 0.5)]
    [InlineData(4.0, 1.0)]
    public void GainMap_AppliesTheWeightOfTheCurrentHeadroom(double headroom, double expectedWeight)
    {
        using var renderer = CreateRenderer();
        RequireScRgb(renderer);
        var tile = ColorTestSupport.Palette(8, 8, seed: 9);
        var map = ColorTestSupport.Gray(4, 4, (x, y) => (byte)((x * 60) + (y * 13)));
        var gainMap = new GainMapImage(map, new GainMapMetadata(new GainMapChannel(0, 2), 0, 2));
        Assert.Equal(expectedWeight, GainMapMath.Weight(headroom, gainMap.Metadata), 12);
        renderer.SetHdrState(new HdrPresentationState(headroom, 80, true));

        var canvas = ColorTestSupport.RenderTile(renderer, ColorTestSupport.Layer(tile) with { GainMap = gainMap });

        for (var y = 0; y < 8; y++)
        {
            for (var x = 0; x < 8; x++)
            {
                var gain = GainMapMath.Sample(map, x, y, 8, 8);
                var expected = GainMapMath.Apply(ColorTestSupport.LinearAt(tile, x, y), gain, expectedWeight, gainMap.Metadata);
                ColorTestSupport.AssertHalf(canvas, x, y, expected, context: $"w={expectedWeight}");
            }
        }

        fixture.AssertNoDebugLayerErrors();
    }

    [Fact]
    public void GainMap_RgbMapWithGammaAndHdrBase_MatchesCpu()
    {
        using var renderer = CreateRenderer();
        RequireScRgb(renderer);
        var tile = ColorTestSupport.HalfImage(6, 6, maxValue: 3f, seed: 21);
        var map = ColorTestSupport.Palette(3, 3, seed: 4);
        var metadata = new GainMapMetadata(
            new GainMapChannel(-1, 1.5, 2.2, 0.02, 0.01),
            new GainMapChannel(-0.5, 2, 1.0),
            new GainMapChannel(0, 1, 0.5),
            0.5,
            2.0,
            baseRenditionIsHdr: true);
        var gainMap = new GainMapImage(map, metadata);
        renderer.SetHdrState(new HdrPresentationState(2.0, 200, true));
        var weight = GainMapMath.Weight(2.0, metadata);

        var canvas = ColorTestSupport.RenderTile(renderer, ColorTestSupport.Layer(tile) with { GainMap = gainMap });

        for (var y = 0; y < 6; y++)
        {
            for (var x = 0; x < 6; x++)
            {
                var (r, g, b, _) = ColorTestSupport.HalfAt(tile, x, y);
                var expected = GainMapMath.Apply(new LinearRgb(r, g, b), GainMapMath.Sample(map, x, y, 6, 6), weight, metadata);
                ColorTestSupport.AssertHalf(canvas, x, y, expected, context: "rgb gain");
            }
        }
    }

    [Fact]
    public void GainMapAndPhotoMask_AreCachedWithTheTileAndCountAgainstTheBudget()
    {
        using var renderer = CreateRenderer();
        var tile = ColorTestSupport.Palette(16, 16);
        var mask = ColorTestSupport.Gray(16, 16, (x, _) => (byte)(x * 16));
        var gain = new GainMapImage(ColorTestSupport.Gray(8, 8, (x, _) => (byte)(x * 30)), new GainMapMetadata(new GainMapChannel(0, 1), 0, 1));
        var layer = ColorTestSupport.Layer(tile) with { DarkAppearance = DarkAppearanceParameters.Default, PhotoMask = mask, GainMap = gain };
        RequireScRgb(renderer);
        renderer.SetHdrState(new HdrPresentationState(2.0, 80, true));
        renderer.Resize(16, 16, 1f, 1f);

        renderer.SetScene(Canvas.Scene(layer));
        renderer.RenderFrame();
        renderer.RenderFrame();
        var stats = renderer.Statistics;
        Assert.Equal(1, stats.TileUploads);
        Assert.Equal(2, stats.AuxiliaryUploads);
        Assert.Equal((16 * 16 * 4) + (16 * 16) + (8 * 8), stats.CachedTileBytes);

        // A new mask instance for the same key is re-uploaded; the gain map stays cached.
        renderer.SetScene(Canvas.Scene(layer with { PhotoMask = ColorTestSupport.Gray(16, 16, (_, y) => (byte)(y * 16)) }));
        renderer.RenderFrame();
        Assert.Equal(3, renderer.Statistics.AuxiliaryUploads);

        // Dropping the colour stages releases the auxiliary textures from the budget.
        renderer.SetScene(Canvas.Scene(layer with { DarkAppearance = null, PhotoMask = null, GainMap = null }));
        renderer.RenderFrame();
        Assert.Equal(16 * 16 * 4, renderer.Statistics.CachedTileBytes);
        Assert.Equal(0, renderer.Statistics.LastFrameColorPipelineDraws);
        fixture.AssertNoDebugLayerErrors();
    }

    internal static GpuAdjustmentStack Stack(string name) => name switch
    {
        "Exposure" => new GpuAdjustmentStack { Exposure = 1.3f },
        "Contrast" => new GpuAdjustmentStack { Contrast = 0.8f },
        "ContrastNegative" => new GpuAdjustmentStack { Contrast = -0.6f },
        "Highlights" => new GpuAdjustmentStack { Highlights = -0.7f },
        "Shadows" => new GpuAdjustmentStack { Shadows = 0.9f },
        "Saturation" => new GpuAdjustmentStack { Saturation = 0.75f },
        "Temperature" => new GpuAdjustmentStack { Temperature = -0.8f },
        "Tint" => new GpuAdjustmentStack { Tint = 0.6f },
        "Sepia" => new GpuAdjustmentStack { Sepia = 0.7f },
        "Levels" => new GpuAdjustmentStack { LevelsGamma = 1.6f },
        "LevelsBlackWhite" => new GpuAdjustmentStack { LevelsBlack = 0.1f, LevelsWhite = 0.85f },
        "Sharpness" => new GpuAdjustmentStack { Sharpness = 0.8f },
        "Everything" => new GpuAdjustmentStack
        {
            Exposure = -0.4f, Contrast = 0.3f, Highlights = 0.4f, Shadows = -0.3f, Saturation = -0.25f, Temperature = 0.35f,
            Tint = -0.2f, Sepia = 0.2f, Sharpness = 0.5f, LevelsBlack = 0.05f, LevelsGamma = 0.8f, LevelsWhite = 0.95f,
        },
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, null),
    };

    private static void RequireScRgb(D3D12CanvasRenderer renderer)
    {
        renderer.Resize(1, 1, 1f, 1f);
        if (renderer.OutputMode != CanvasOutputMode.ScRgbFp16)
        {
            Assert.Skip($"The FP16 scRGB swap chain is unavailable here ({renderer.SwapChainError}); gain maps then render at headroom 1.");
        }
    }
}
