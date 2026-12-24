using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Color;

namespace PreviewClone.Core.Tests.ColorMath;

public sealed class ColorSpacesTests
{
    [Fact]
    public void SrgbTransfer_MatchesKnownValuesAndRoundTripsExtendedRange()
    {
        TestSupport.Near(0.214041140, ColorSpaces.SrgbToLinear(0.5), 1e-9);
        TestSupport.Near(0.04045 / 12.92, ColorSpaces.SrgbToLinear(0.04045), 1e-15);
        TestSupport.Near(1.0, ColorSpaces.SrgbToLinear(1.0), 1e-15);
        foreach (var v in new[] { -0.5, -0.001, 0.0, 0.002, 0.2, 0.8, 1.0, 1.7, 12.0 })
        {
            TestSupport.Near(v, ColorSpaces.SrgbToLinear(ColorSpaces.LinearToSrgb(v)), 1e-12);
        }
    }

    [Fact]
    public void SrgbByteLut_RoundTripsEveryCodeValue()
    {
        for (var i = 0; i < 256; i++)
        {
            Assert.Equal((byte)i, ColorSpaces.LinearToSrgbByte(ColorSpaces.SrgbByteToLinear((byte)i)));
        }

        Assert.Equal(0, ColorSpaces.LinearToSrgbByte(double.NaN));
        Assert.Equal(255, ColorSpaces.LinearToSrgbByte(4.0));
    }

    [Theory]
    [InlineData(255, 255, 255, 1.0, 0.0, 0.0)]
    [InlineData(255, 0, 0, 0.62796, 0.22486, 0.12585)]
    [InlineData(0, 255, 0, 0.86644, -0.23389, 0.17950)]
    [InlineData(0, 0, 255, 0.45201, -0.03246, -0.31153)]
    public void OkLab_MatchesOttossonReferenceValues(byte r, byte g, byte b, double l, double a, double bb)
    {
        var lab = ColorSpaces.SrgbToOkLab(new ColorRgba(r, g, b, 255));
        TestSupport.Near(l, lab.L, 5e-4);
        TestSupport.Near(a, lab.A, 5e-4);
        TestSupport.Near(bb, lab.B, 5e-4);
    }

    [Fact]
    public void OkLab_RoundTripsLinearColoursIncludingHdr()
    {
        var random = new Random(1234);
        for (var i = 0; i < 500; i++)
        {
            var c = new LinearRgb(random.NextDouble() * 1.5, random.NextDouble(), random.NextDouble() * 3);
            var back = ColorSpaces.OkLabToLinearSrgb(ColorSpaces.LinearSrgbToOkLab(c));
            Assert.True(back.IsNear(c, 1e-6), $"{c} -> {back}");
        }
    }

    [Fact]
    public void OkLch_RoundTripsAndReportsBlueHue()
    {
        var blue = ColorSpaces.ToOkLch(ColorSpaces.SrgbToOkLab(new ColorRgba(0, 0, 255, 255)));
        TestSupport.Near(264.05, blue.H, 0.05);
        TestSupport.Near(0.3132, blue.C, 5e-4);
        var lab = new OkLab(0.6, -0.1, 0.05);
        var back = ColorSpaces.ToOkLab(ColorSpaces.ToOkLch(lab));
        TestSupport.Near(lab.A, back.A, 1e-12);
        TestSupport.Near(lab.B, back.B, 1e-12);
        Assert.Equal(0, ColorSpaces.ToOkLch(new OkLab(0.5, 0, 0)).H);
    }

    [Fact]
    public void FitChromaToSrgbGamut_ReducesChromaOnlyWhenOutOfGamut()
    {
        var outOfGamut = new OkLch(0.7, 0.4, 264);
        var fitted = ColorSpaces.FitChromaToSrgbGamut(outOfGamut);
        Assert.Equal(outOfGamut.L, fitted.L);
        Assert.Equal(outOfGamut.H, fitted.H);
        Assert.InRange(fitted.C, 0.01, 0.4 - 1e-3);
        Assert.True(ColorSpaces.IsInSrgbGamut(ColorSpaces.OkLabToLinearSrgb(ColorSpaces.ToOkLab(fitted)), 1e-5));

        var inside = new OkLch(0.6, 0.05, 30);
        Assert.Equal(inside, ColorSpaces.FitChromaToSrgbGamut(inside));
    }

    [Fact]
    public void HueDistance_WrapsAround()
    {
        TestSupport.Near(2, OkLch.HueDistance(359, 1));
        TestSupport.Near(180, OkLch.HueDistance(0, 180));
        TestSupport.Near(10, OkLch.HueDistance(100, 90));
    }
}
