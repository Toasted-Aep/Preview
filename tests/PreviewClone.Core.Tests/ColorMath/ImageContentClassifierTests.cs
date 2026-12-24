using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Tests.ColorMath;

public sealed class ImageContentClassifierTests
{
    [Fact]
    public void ColourfulPhoto_IsContinuousTone()
    {
        var random = new Random(7);
        var sample = Build(64, 64, (x, y) => (
            (byte)(128 + (90 * Math.Sin(x / 7.0))),
            (byte)(128 + (90 * Math.Cos(y / 5.0))),
            (byte)random.Next(40, 220)));
        Assert.Equal(ImageContentClass.ContinuousTone, ImageContentClassifier.Classify(sample));
    }

    [Fact]
    public void BlackTextOnWhite_IsBilevel()
    {
        var sample = Build(64, 64, (x, y) =>
        {
            var v = (byte)((y % 8 < 3 && x % 6 < 4) ? 0 : 255);
            if (y % 8 == 3 && x % 6 < 4)
            {
                v = 128;
            }

            return (v, v, v);
        });
        var stats = ImageContentClassifier.Analyze(sample);
        Assert.Equal(ImageContentClass.Bilevel, stats.Class);
        Assert.True(stats.ExtremesShare >= ImageContentClassifier.BilevelExtremesShare);
    }

    [Fact]
    public void FewGrayLevels_IsMonochrome()
    {
        var sample = Build(64, 64, (x, y) =>
        {
            var v = (byte)(((x / 4) + (y / 4)) % 4 * 85);
            return (v, v, v);
        });
        var stats = ImageContentClassifier.Analyze(sample);
        Assert.Equal(ImageContentClass.Monochrome, stats.Class);
        TestSupport.Near(2.0, stats.LumaEntropyBits, 0.05);
    }

    [Fact]
    public void GrayAndColourGradients_AreContinuousTone()
    {
        var gray = Build(64, 64, (x, _) => ((byte)(x * 255 / 63), (byte)(x * 255 / 63), (byte)(x * 255 / 63)));
        var colour = Build(64, 64, (x, y) => ((byte)(x * 4), (byte)(y * 4), (byte)(255 - (x * 4))));
        Assert.Equal(ImageContentClass.ContinuousTone, ImageContentClassifier.Classify(gray));
        Assert.Equal(ImageContentClass.ContinuousTone, ImageContentClassifier.Classify(colour));
    }

    [Fact]
    public void TinyOrTransparentSamples_AreUnknown()
    {
        Assert.Equal(ImageContentClass.Unknown, ImageContentClassifier.Classify(ImageFrameBuffer.CreateFilled(3, 3, 10, 20, 30, 255)));
        Assert.Equal(ImageContentClass.Unknown, ImageContentClassifier.Classify(ImageFrameBuffer.Create(64, 64, PixelFormatKind.Bgra8Premultiplied)));
    }

    [Fact]
    public void Classification_IsDeterministicAndSubsamplesLargeImages()
    {
        var random = new Random(3);
        var big = Build(400, 300, (_, _) => ((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256)));
        var first = ImageContentClassifier.Analyze(big);
        var second = ImageContentClassifier.Analyze(big);
        Assert.Equal(first, second);
        Assert.True(first.SampledPixels <= ImageContentClassifier.MaxSamples);
        Assert.Equal(ImageContentClass.ContinuousTone, first.Class);
    }

    private static ImageFrameBuffer Build(int w, int h, Func<int, int, (byte R, byte G, byte B)> pixel)
    {
        var buffer = ImageFrameBuffer.Create(w, h, PixelFormatKind.Bgra8Straight);
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var (r, g, b) = pixel(x, y);
                var px = buffer.GetPixel(x, y);
                px[0] = b;
                px[1] = g;
                px[2] = r;
                px[3] = 255;
            }
        }

        return buffer;
    }
}
