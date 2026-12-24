using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging.Abstractions;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;
using PreviewClone.Rendering3D.Internal;

namespace PreviewClone.Rendering3D.Tests;

/// <summary>16-bit PNG and TIFF textures (often normal and roughness maps) become the same GPU textures as their 8-bit rendition.</summary>
public sealed class SixteenBitTextureTests
{
    [Theory]
    [InlineData(PixelFormatKind.Rgba16Straight, true)]
    [InlineData(PixelFormatKind.Rgba16Straight, false)]
    [InlineData(PixelFormatKind.Gray16, false)]
    public void Convert_EqualsTheEightBitRendition(PixelFormatKind format, bool srgb)
    {
        var wide = Wide(format);
        var decoder = new TextureDecoder(null, NullLogger.Instance);

        var expected = decoder.Convert(SixteenBitPixels.ToEightBit(wide), srgb, hasAlpha: false);
        var actual = decoder.Convert(wide, srgb, hasAlpha: false);

        Assert.Equal((expected.Width, expected.Height, expected.Format), (actual.Width, actual.Height, actual.Format));
        Assert.Equal(expected.Mips, actual.Mips);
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
