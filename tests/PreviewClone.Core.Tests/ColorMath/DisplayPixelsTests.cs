using System.Runtime.InteropServices;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Tests.ColorMath;

/// <summary>Frames as the App shows them: 8-bit rows and thumbnails, also of frames whose 8-bit colour copy is too large.</summary>
public sealed class DisplayPixelsTests
{
    /// <summary>The thumbnail of a large 16-bit gray scan stayed empty: its colour copy has twice the size and was over the limit.</summary>
    [Theory]
    [InlineData(PixelFormatKind.Gray16)]
    [InlineData(PixelFormatKind.Gray8)]
    public void Thumbnail_NeedsNoCopyOfTheWholeFrame(PixelFormatKind format)
    {
        var frame = Create(format, 300, 200, (x, _) => x < 150 ? 0.25f : 0.75f);
        using var limit = ImageBufferLimit.Use((300 * 200 * 4) - 1);

        var thumbnail = DisplayPixels.CreateThumbnail(frame, 30);

        Assert.Equal((30, 20, PixelFormatKind.Bgra8Premultiplied), (thumbnail.Width, thumbnail.Height, thumbnail.Format));
        for (var y = 0; y < 20; y++)
        {
            Assert.Equal([64, 64, 64, 255], thumbnail.GetRowReadOnly(y)[..4].ToArray());
            Assert.Equal([191, 191, 191, 255], thumbnail.GetRowReadOnly(y)[^4..].ToArray());
        }
    }

    /// <summary>Every pixel is the mean of the pixels it covers, in every format; sizes that do not divide evenly leave nothing out.</summary>
    [Theory]
    [InlineData(PixelFormatKind.Bgra8Premultiplied, 97, 61, 20)]
    [InlineData(PixelFormatKind.Bgra8Straight, 64, 64, 16)]
    [InlineData(PixelFormatKind.Gray8, 31, 90, 17)]
    [InlineData(PixelFormatKind.Gray16, 97, 61, 20)]
    [InlineData(PixelFormatKind.Rgba16Straight, 97, 61, 20)]
    [InlineData(PixelFormatKind.Rgba16Float, 40, 10, 8)]
    [InlineData(PixelFormatKind.Rgba32Float, 41, 11, 8)]
    [InlineData(PixelFormatKind.Gray16, 12, 9, 50)]
    [InlineData(PixelFormatKind.Rgba16Straight, 500, 1, 10)]
    public void Thumbnail_IsTheMeanOfWhatItCovers(PixelFormatKind format, int width, int height, int side)
    {
        var random = new Random(3);
        var values = Enumerable.Range(0, width * height).Select(_ => random.NextSingle()).ToArray();
        var frame = Create(format, width, height, (x, y) => values[(y * width) + x]);
        var rows = Enumerable.Range(0, height).Select(y =>
        {
            var row = new byte[width * 4];
            DisplayPixels.ReadRow(frame, y, row);
            return row;
        }).ToArray();

        var thumbnail = DisplayPixels.CreateThumbnail(frame, side);

        Assert.NotSame(frame, thumbnail);
        Assert.True(Math.Max(thumbnail.Width, thumbnail.Height) <= side);
        for (var y = 0; y < thumbnail.Height; y++)
        {
            for (var x = 0; x < thumbnail.Width; x++)
            {
                for (var c = 0; c < 4; c++)
                {
                    var covered = from sy in Enumerable.Range(y * height / thumbnail.Height, ((y + 1) * height / thumbnail.Height) - (y * height / thumbnail.Height))
                                  from sx in Enumerable.Range(x * width / thumbnail.Width, ((x + 1) * width / thumbnail.Width) - (x * width / thumbnail.Width))
                                  select (int)rows[sy][(sx * 4) + c];
                    Assert.Equal((byte)covered.Average(), thumbnail.GetRowReadOnly(y)[(x * 4) + c]);
                }
            }
        }
    }

    [Theory]
    [InlineData(PixelFormatKind.Bgra8Premultiplied)]
    [InlineData(PixelFormatKind.Bgra8Straight)]
    [InlineData(PixelFormatKind.Gray8)]
    [InlineData(PixelFormatKind.Gray16)]
    [InlineData(PixelFormatKind.Rgba16Straight)]
    [InlineData(PixelFormatKind.Rgba16Float)]
    [InlineData(PixelFormatKind.Rgba32Float)]
    public void Row_HoldsTheSameToneInEveryFormat(PixelFormatKind format)
    {
        var row = new byte[3 * 4];
        DisplayPixels.ReadRow(Create(format, 3, 1, (x, _) => x switch { 0 => 0f, 1 => 0.4f, _ => 1f }), 0, row);
        Assert.Equal([0, 0, 0, 255], row[..4]);
        Assert.Equal([102, 102, 102, 255], row[4..8]);
        Assert.Equal([255, 255, 255, 255], row[8..]);
    }

    [Fact]
    public void Row_ThatIsTooShort_IsRefused()
        => Assert.Throws<ArgumentException>(() => DisplayPixels.ReadRow(Create(PixelFormatKind.Gray8, 3, 1, (_, _) => 0), 0, new byte[11]));

    /// <summary>An opaque gray picture whose encoded (sRGB) tones are given.</summary>
    private static ImageFrameBuffer Create(PixelFormatKind format, int width, int height, Func<int, int, float> tone)
    {
        var frame = ImageFrameBuffer.Create(width, height, format);
        for (var y = 0; y < height; y++)
        {
            var row = frame.GetRow(y);
            for (var x = 0; x < width; x++)
            {
                var value = tone(x, y);
                var linear = (float)ColorSpaces.SrgbToLinear(value);
                for (var c = 0; c < 4; c++)
                {
                    switch (format)
                    {
                        case PixelFormatKind.Gray8:
                            row[x] = (byte)MathF.Round(value * 255f);
                            break;
                        case PixelFormatKind.Gray16:
                            MemoryMarshal.Cast<byte, ushort>(row)[x] = (ushort)MathF.Round(value * 65535f);
                            break;
                        case PixelFormatKind.Rgba16Straight:
                            MemoryMarshal.Cast<byte, ushort>(row)[(x * 4) + c] = c == 3 ? ushort.MaxValue : (ushort)MathF.Round(value * 65535f);
                            break;
                        case PixelFormatKind.Rgba16Float:
                            MemoryMarshal.Cast<byte, Half>(row)[(x * 4) + c] = c == 3 ? Half.One : (Half)linear;
                            break;
                        case PixelFormatKind.Rgba32Float:
                            MemoryMarshal.Cast<byte, float>(row)[(x * 4) + c] = c == 3 ? 1f : linear;
                            break;
                        default:
                            row[(x * 4) + c] = c == 3 ? (byte)255 : (byte)MathF.Round(value * 255f);
                            break;
                    }
                }
            }
        }

        return frame;
    }
}
