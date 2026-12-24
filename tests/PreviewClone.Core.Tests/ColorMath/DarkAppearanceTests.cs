using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Tests.ColorMath;

public sealed class DarkAppearanceTests
{
    private static readonly DarkAppearanceParameters P = DarkAppearanceParameters.Default;

    [Fact]
    public void Defaults_MatchPaperAndInkColours()
    {
        TestSupport.Near(0.235, P.PaperL, 0.002);
        TestSupport.Near(0.946, P.InkL, 0.002);
        Assert.Equal(new ColorRgba(0x1E, 0x1E, 0x1E, 255), P.PaperColor);
        Assert.Equal(new ColorRgba(0xED, 0xED, 0xED, 255), P.InkColor);
    }

    [Fact]
    public void White_MapsToPaperFloor_AndBlackToInk()
    {
        Assert.Equal(new ColorRgba(0x1E, 0x1E, 0x1E, 255), DarkAppearanceMath.Map(ColorRgba.White, P));
        Assert.Equal(new ColorRgba(0xED, 0xED, 0xED, 255), DarkAppearanceMath.Map(ColorRgba.Black, P));
        Assert.Equal(128, DarkAppearanceMath.Map(new ColorRgba(255, 255, 255, 128), P).A);
    }

    [Theory]
    [InlineData(0, 0, 255)]
    [InlineData(0, 102, 204)]
    [InlineData(255, 140, 0)]
    [InlineData(220, 30, 40)]
    public void SaturatedColours_KeepHueWithinTwoDegrees(byte r, byte g, byte b)
    {
        var source = ColorSpaces.ToOkLch(ColorSpaces.SrgbToOkLab(new ColorRgba(r, g, b, 255)));
        var mapped = ColorSpaces.ToOkLch(ColorSpaces.SrgbToOkLab(DarkAppearanceMath.Map(new ColorRgba(r, g, b, 255), P)));
        Assert.True(OkLch.HueDistance(source.H, mapped.H) <= 2.0, $"hue {source.H} -> {mapped.H}");
        Assert.True(mapped.C > 0.05, "chroma must survive (not grayed out)");
        TestSupport.Near(DarkAppearanceMath.MapLightness(source.L, P), mapped.L, 0.01);
    }

    [Fact]
    public void Mapping_IsMonotonicDecreasingInLightness()
    {
        var previous = double.MaxValue;
        for (var v = 0; v < 256; v++)
        {
            var mapped = ColorSpaces.SrgbToOkLab(DarkAppearanceMath.Map(new ColorRgba((byte)v, (byte)v, (byte)v, 255), P)).L;
            Assert.True(mapped <= previous + 1e-12, $"gray {v}: {mapped} > {previous}");
            previous = mapped;
        }

        for (var l = 0.0; l < 1.0; l += 0.05)
        {
            Assert.True(DarkAppearanceMath.MapLightness(l + 0.05, P) < DarkAppearanceMath.MapLightness(l, P));
        }
    }

    [Fact]
    public void ChromaScaleZero_ProducesNeutralGray_AndInvalidLightnessThrows()
    {
        var gray = DarkAppearanceMath.Map(new ColorRgba(0, 0, 255, 255), P with { ChromaScale = 0 });
        Assert.InRange(Math.Abs(gray.R - gray.B), 0, 1);
        Assert.InRange(Math.Abs(gray.G - gray.B), 0, 1);
        Assert.Throws<ArgumentOutOfRangeException>(() => P with { PaperL = 1.2 });
        Assert.Throws<ArgumentOutOfRangeException>(() => P with { InkL = double.NaN });
        Assert.Throws<ArgumentOutOfRangeException>(() => P with { ChromaScale = -1 });
    }

    [Fact]
    public void ApplyToTile_KeepsMaskedPhotoPixels_AndMixesPartialCoverageInLinearLight()
    {
        var tile = ImageFrameBuffer.CreateFilled(3, 1, 255, 255, 255, 255);
        var mask = ImageFrameBuffer.Create(3, 1, PixelFormatKind.Gray8);
        mask.Pixels[0] = 0;
        mask.Pixels[1] = 255;
        mask.Pixels[2] = 128;

        var result = DarkAppearanceMath.ApplyToTile(tile, P, mask);

        Assert.Equal(PixelFormatKind.Bgra8Premultiplied, result.Format);
        Assert.Equal(new byte[] { 0x1E, 0x1E, 0x1E, 255 }, result.GetPixel(0, 0).ToArray());
        Assert.Equal(new byte[] { 255, 255, 255, 255 }, result.GetPixel(1, 0).ToArray());
        var paper = ColorSpaces.SrgbByteToLinear(0x1E);
        var m = 128 / 255.0;
        var expected = ColorSpaces.LinearToSrgbByte((paper * (1 - m)) + m);
        Assert.InRange(result.GetPixel(2, 0)[0], expected - 1, expected + 1);
        Assert.Throws<ArgumentException>(() => DarkAppearanceMath.ApplyToTile(tile, P, ImageFrameBuffer.Create(2, 1, PixelFormatKind.Gray8)));
    }

    [Fact]
    public void ApplyToTile_PreservesPremultipliedAlpha()
    {
        var tile = ImageFrameBuffer.CreateFilled(1, 1, 128, 128, 128, 128);
        var result = DarkAppearanceMath.ApplyToTile(tile, P);
        var px = result.GetPixel(0, 0);
        Assert.Equal(128, px[3]);
        Assert.InRange(px[0], 14, 16);
    }
}
