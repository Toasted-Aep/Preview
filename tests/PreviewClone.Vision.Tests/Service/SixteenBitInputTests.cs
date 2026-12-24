using System.Runtime.InteropServices;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;
using PreviewClone.Vision.Imaging;

namespace PreviewClone.Vision.Tests.Service;

/// <summary>16-bit images reach the recognisers and models as their 8-bit rendition.</summary>
public sealed class SixteenBitInputTests
{
    [Theory]
    [InlineData(PixelFormatKind.Rgba16Straight)]
    [InlineData(PixelFormatKind.Gray16)]
    public void Conversions_EqualTheEightBitRendition(PixelFormatKind format)
    {
        var wide = Wide(format);
        var narrow = SixteenBitPixels.ToEightBit(wide);

        Assert.Equal(PixelConverter.ToRgb24(narrow), PixelConverter.ToRgb24(wide));
        Assert.Equal(PixelConverter.ToBgra32(narrow, premultiplied: true), PixelConverter.ToBgra32(wide, premultiplied: true));
        Assert.Equal(PixelConverter.ToBgra32(narrow, premultiplied: false), PixelConverter.ToBgra32(wide, premultiplied: false));
        Assert.All(PixelConverter.ToGray8(narrow).Zip(PixelConverter.ToGray8(wide)), p => Assert.Equal(p.First, p.Second));
    }

    private static ImageFrameBuffer Wide(PixelFormatKind format)
    {
        var frame = ImageFrameBuffer.Create(32, 24, format);
        var values = MemoryMarshal.Cast<byte, ushort>(frame.Pixels.AsSpan());
        for (var i = 0; i < 32 * 24; i++)
        {
            if (format == PixelFormatKind.Gray16)
            {
                values[i] = (ushort)(i * 7919);
                continue;
            }

            values[i * 4] = (ushort)(i * 7919);
            values[(i * 4) + 1] = (ushort)(i * 104729);
            values[(i * 4) + 2] = (ushort)(65535 - (i * 83));
            values[(i * 4) + 3] = ushort.MaxValue;
        }

        return frame;
    }
}
