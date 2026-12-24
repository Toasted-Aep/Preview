using PreviewClone.Core.Documents;
using PreviewClone.Imaging.Codecs;
using PreviewClone.Imaging.Codecs.GainMaps;

namespace PreviewClone.Imaging.Tests;

/// <summary>A gain map that has to be re-encoded (rotated, cropped, neutral under markup) stays close to its samples, edges included.</summary>
public sealed class GainMapEncodingTests
{
    [Theory]
    [InlineData(PixelFormatKind.Gray8)]
    [InlineData(PixelFormatKind.Bgra8Straight)]
    public void HardEdges_SurviveTheJpeg(PixelFormatKind format)
    {
        // A bright, textured map with a neutral (0) rectangle that falls on no block boundary, as markup leaves it.
        var map = ImageFrameBuffer.Create(96, 80, format);
        for (var y = 0; y < map.Height; y++)
        {
            for (var x = 0; x < map.Width; x++)
            {
                var covered = x is >= 27 and < 58 && y is >= 21 and < 46;
                var pixel = map.GetPixel(x, y);
                for (var i = 0; i < pixel.Length; i++)
                {
                    pixel[i] = covered ? (byte)0 : (byte)(150 + (i * 20) + (40 * Math.Sin(x * 0.21) * Math.Cos(y * 0.17)));
                }

                if (pixel.Length == 4)
                {
                    pixel[3] = 255;
                }
            }
        }

        using var wic = new WicFactory();
        var decoded = GainMapJpegCodec.Decode(wic, GainMapJpegCodec.Encode(wic, map), TestContext.Current.CancellationToken);

        var worst = 0;
        for (var y = 0; y < map.Height; y++)
        {
            for (var x = 0; x < map.Width; x++)
            {
                for (var i = 0; i < Math.Min(3, map.BytesPerPixel); i++)
                {
                    worst = Math.Max(worst, Math.Abs(map.GetPixel(x, y)[i] - decoded.GetPixel(x, y)[i]));
                }
            }
        }

        Assert.InRange(worst, 0, 4);
    }
}
