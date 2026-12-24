using System.Runtime.InteropServices;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;
using PreviewClone.Vault.Capture;

namespace PreviewClone.Vault.Tests;

/// <summary>A signature scanned with 16 bits per channel is read like its 8-bit rendition.</summary>
public sealed class SixteenBitCaptureTests
{
    [Theory]
    [InlineData(PixelFormatKind.Rgba16Straight)]
    [InlineData(PixelFormatKind.Gray16)]
    public void FromFrame_MatchesTheEightBitRendition(PixelFormatKind format)
    {
        var wide = Wide(format);
        if (format == PixelFormatKind.Rgba16Straight)
        {
            // One transparent pixel: read as paper white.
            MemoryMarshal.Cast<byte, ushort>(wide.GetPixel(3, 2))[3] = 0;
        }

        var deep = GrayImage.FromFrame(wide, 1_000_000, out _);
        var reference = GrayImage.FromFrame(SixteenBitPixels.ToEightBit(wide), 1_000_000, out _);

        for (var y = 0; y < 24; y++)
        {
            for (var x = 0; x < 32; x++)
            {
                Assert.InRange(deep[x, y] - reference[x, y], -0.004f, 0.004f);
            }
        }

        if (format == PixelFormatKind.Rgba16Straight)
        {
            Assert.Equal(1f, deep[3, 2]);
        }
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
