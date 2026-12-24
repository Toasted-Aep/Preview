using System.Runtime.InteropServices;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;
using PreviewClone.Pdf.Editing;

namespace PreviewClone.Pdf.Tests;

/// <summary>PDF images hold 8 bits per channel: 16-bit frames are written with their rounded values.</summary>
public sealed class SixteenBitImageTests
{
    [Theory]
    [InlineData(PixelFormatKind.Rgba16Straight)]
    [InlineData(PixelFormatKind.Gray16)]
    public void SamplesForPdfium_EqualTheEightBitRendition(PixelFormatKind format)
    {
        var wide = Wide(format);
        var narrow = SixteenBitPixels.ToEightBit(wide);

        var expected = ImageBitmapConverter.Convert(narrow);
        var actual = ImageBitmapConverter.Convert(wide);

        Assert.Equal((expected.Width, expected.Height, expected.Format, expected.Stride), (actual.Width, actual.Height, actual.Format, actual.Stride));
        Assert.Equal(expected.Pixels, actual.Pixels);
        Assert.Equal(PdfiumImageObjectEditor.Split(narrow).Rgb, PdfiumImageObjectEditor.Split(wide).Rgb);
    }

    [Fact]
    public void Transparency_IsKept()
    {
        var wide = Wide(PixelFormatKind.Rgba16Straight);
        MemoryMarshal.Cast<byte, ushort>(wide.GetPixel(3, 2))[3] = 0x4040;

        var actual = ImageBitmapConverter.Convert(wide);

        var i = ((2 * 32) + 3) * 4;
        var source = MemoryMarshal.Cast<byte, ushort>(wide.GetPixel(3, 2));
        Assert.Equal([SixteenBitPixels.ToByte(source[2]), SixteenBitPixels.ToByte(source[1]), SixteenBitPixels.ToByte(source[0]), (byte)0x40], actual.Pixels[i..(i + 4)]);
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
