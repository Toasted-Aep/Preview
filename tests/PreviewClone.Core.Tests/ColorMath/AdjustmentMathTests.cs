using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Tests.ColorMath;

public sealed class AdjustmentMathTests
{
    private static readonly LinearRgb[] Samples =
    [
        new(0, 0, 0), new(0.01, 0.02, 0.03), new(0.18, 0.18, 0.18), new(0.8, 0.3, 0.1), new(1, 1, 1), new(2.5, 1.2, 4.0), new(-0.1, 0.5, 0.2),
    ];

    [Fact]
    public void IdentityStack_ReturnsInputExactly()
    {
        foreach (var c in Samples)
        {
            Assert.Equal(c, AdjustmentMath.ApplyPointOperations(c, GpuAdjustmentStack.Identity));
        }
    }

    [Fact]
    public void Exposure_ScalesLinearLightWithoutClipping()
    {
        var c = AdjustmentMath.ApplyExposure(new LinearRgb(0.25, 1.0, 3.0), 1f);
        Assert.Equal(new LinearRgb(0.5, 2.0, 6.0), c);
        Assert.True(AdjustmentMath.ApplyExposure(LinearRgb.White, -1f).IsNear(new LinearRgb(0.5, 0.5, 0.5)));
    }

    [Fact]
    public void Contrast_DarkensShadowsBrightensLights_KeepsBlackWhiteAndHdr()
    {
        var dark = Gray(0.05);
        var light = Gray(0.6);
        Assert.True(AdjustmentMath.ApplyContrast(dark, 1f).R < dark.R);
        Assert.True(AdjustmentMath.ApplyContrast(light, 1f).R > light.R);
        Assert.True(AdjustmentMath.ApplyContrast(dark, -1f).R > dark.R);
        TestSupport.Near(1.0, AdjustmentMath.ApplyContrast(LinearRgb.White, 1f).R, 1e-12);
        var hdr = AdjustmentMath.ApplyContrast(Gray(2.0), 1f);
        Assert.True(hdr.R > 1.0 && hdr.R < 2.0, $"HDR value must stay above 1.0, got {hdr.R}");
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(-1f)]
    public void ContrastCurve_IsMonotonicAcrossSdrAndHdr(float contrast)
    {
        var previous = -1.0;
        for (var p = 0.0; p <= 3.0; p += 0.01)
        {
            var v = AdjustmentMath.ContrastCurve(p, contrast);
            Assert.True(v > previous, $"not increasing at {p}");
            previous = v;
        }
    }

    [Fact]
    public void Highlights_AffectOnlyBrightTones_AndScaleHdrWithoutClipping()
    {
        TestSupport.Near(0.5, AdjustmentMath.ApplyHighlightsShadows(LinearRgb.White, -1f, 0f).R, 1e-12);
        TestSupport.Near(2.0, AdjustmentMath.ApplyHighlightsShadows(Gray(4.0), -1f, 0f).R, 1e-12);
        TestSupport.Near(8.0, AdjustmentMath.ApplyHighlightsShadows(Gray(4.0), 1f, 0f).R, 1e-12);
        Assert.Equal(Gray(0.05), AdjustmentMath.ApplyHighlightsShadows(Gray(0.05), -1f, 0f));
    }

    [Fact]
    public void Shadows_LiftDeepShadows_LeaveMidGrayAndBlack()
    {
        TestSupport.Near(0.02, AdjustmentMath.ApplyHighlightsShadows(Gray(0.01), 0f, 1f).R, 1e-12);
        TestSupport.Near(0.18, AdjustmentMath.ApplyHighlightsShadows(Gray(0.18), 0f, 1f).R, 1e-12);
        Assert.Equal(LinearRgb.Black, AdjustmentMath.ApplyHighlightsShadows(LinearRgb.Black, 0f, 1f));
        Assert.True(AdjustmentMath.ApplyHighlightsShadows(Gray(0.05), 0f, -1f).R < 0.05);
    }

    [Fact]
    public void Saturation_MovesAroundLuminance()
    {
        var c = new LinearRgb(0.8, 0.3, 0.1);
        var gray = AdjustmentMath.ApplySaturation(c, -1f);
        TestSupport.Near(c.Luminance, gray.R, 1e-12);
        TestSupport.Near(gray.R, gray.B, 1e-12);
        var vivid = AdjustmentMath.ApplySaturation(c, 0.5f);
        Assert.True(vivid.R - vivid.B > c.R - c.B);
        TestSupport.Near(c.Luminance, vivid.Luminance, 1e-12);
    }

    [Fact]
    public void TemperatureAndTint_AreLuminanceNeutralWhiteBalanceGains()
    {
        var warm = AdjustmentMath.ApplyWhiteBalance(LinearRgb.White, 1f, 0f);
        Assert.True(warm.R > warm.G && warm.G > warm.B);
        TestSupport.Near(1.0, warm.Luminance, 1e-12);
        var magenta = AdjustmentMath.ApplyWhiteBalance(LinearRgb.White, 0f, 1f);
        Assert.True(magenta.G < magenta.R && magenta.G < magenta.B);
        var cool = AdjustmentMath.ApplyWhiteBalance(LinearRgb.White, -1f, 0f);
        Assert.True(cool.B > cool.R);
    }

    [Fact]
    public void GrayPoint_ProducesWhiteBalanceThatNeutralisesTheSample()
    {
        var sample = new LinearRgb(0.45, 0.4, 0.36);
        var (temperature, tint) = AdjustmentMath.GrayPointToWhiteBalance(sample);
        var neutral = AdjustmentMath.ApplyWhiteBalance(sample, temperature, tint);
        TestSupport.Near(neutral.R, neutral.G, 1e-6);
        TestSupport.Near(neutral.G, neutral.B, 1e-6);
        Assert.Equal((0f, 0f), AdjustmentMath.GrayPointToWhiteBalance(new LinearRgb(0, 1, 1)));
    }

    [Fact]
    public void Sepia_TintsWarmAndPreservesLuminance()
    {
        var c = AdjustmentMath.ApplySepia(Gray(0.5), 1f);
        Assert.True(c.R > c.G && c.G > c.B);
        TestSupport.Near(0.5, c.Luminance, 1e-12);
    }

    [Fact]
    public void Levels_MapBlackAndWhite_ContinueAboveWhite_AndGammaBrightens()
    {
        static double Enc(double v) => ColorSpaces.SrgbToLinear(v);
        TestSupport.Near(1.0, AdjustmentMath.LevelsChannel(Enc(0.8), 0.2f, 1f, 0.8f), 1e-6);
        Assert.Equal(0.0, AdjustmentMath.LevelsChannel(Enc(0.1), 0.2f, 1f, 0.8f));
        Assert.True(AdjustmentMath.LevelsChannel(Enc(0.9), 0.2f, 1f, 0.8f) > 1.0);
        Assert.True(AdjustmentMath.LevelsChannel(Enc(0.5), 0f, 2f, 1f) > Enc(0.5));
        Assert.True(AdjustmentMath.LevelsChannel(3.0, 0f, 1f, 1f) > 1.0);
    }

    [Fact]
    public void FullStack_NeverClipsHdrAndStaysMonotonicOnGrayRamp()
    {
        var stack = new GpuAdjustmentStack { Contrast = 1, Highlights = -1, Shadows = 1, Saturation = 0.5f, Temperature = 0.3f, Sepia = 0.2f };
        var hdr = AdjustmentMath.ApplyPointOperations(new LinearRgb(4, 4, 4), stack);
        Assert.True(hdr.Max > 1.0 && double.IsFinite(hdr.Max));
        var previous = -1.0;
        for (var v = 0.0; v <= 8.0; v += 0.005)
        {
            var y = AdjustmentMath.ApplyPointOperations(Gray(v), stack).Luminance;
            Assert.True(y >= previous - 1e-12, $"luminance decreased at {v}");
            previous = y;
        }
    }

    [Fact]
    public void Sharpen_AddsScaledHighPass()
    {
        Assert.Equal(new LinearRgb(1.5, 1.5, 1.5), AdjustmentMath.Sharpen(LinearRgb.White, Gray(0.5), 0.5f));
        Assert.Equal(LinearRgb.White, AdjustmentMath.Sharpen(LinearRgb.White, Gray(0.5), 0f));
    }

    private static LinearRgb Gray(double v) => new(v, v, v);
}
