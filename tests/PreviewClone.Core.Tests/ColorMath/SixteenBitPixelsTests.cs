using System.Runtime.InteropServices;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Tests.ColorMath;

/// <summary>The 16-bit integer formats: exact conversions, markup burn-in, histogram and the CPU adjustment processor.</summary>
public sealed class SixteenBitPixelsTests
{
    [Theory]
    [InlineData(PixelFormatKind.Rgba16Straight, 8, true)]
    [InlineData(PixelFormatKind.Gray16, 2, false)]
    public void Formats_AreIntegerSixteenBit_NeverHdr(PixelFormatKind format, int bytesPerPixel, bool alpha)
    {
        Assert.Equal(bytesPerPixel, format.BytesPerPixel());
        Assert.Equal(alpha, format.HasAlphaChannel());
        Assert.Equal(16, format.BitsPerChannel());
        Assert.True(format.IsInteger16());
        Assert.False(format.IsFloatingPoint());
        Assert.False(format.IsPremultiplied());
        Assert.All(new[] { PixelFormatKind.Bgra8Premultiplied, PixelFormatKind.Bgra8Straight, PixelFormatKind.Gray8, PixelFormatKind.Rgba16Float, PixelFormatKind.Rgba32Float }, f => Assert.False(f.IsInteger16()));
    }

    [Fact]
    public void LinearConversion_RoundTripsEveryValue_AndMatchesTheExactCurve()
    {
        for (var i = 0; i <= ushort.MaxValue; i++)
        {
            var linear = SixteenBitPixels.ToLinear((ushort)i);
            Assert.Equal((float)ColorSpaces.SrgbToLinear(i / 65535.0), linear);
            Assert.Equal(i, SixteenBitPixels.FromLinear(linear));
        }

        for (var i = 0; i <= 200_000; i++)
        {
            var linear = i / 200_000f;
            Assert.InRange(SixteenBitPixels.FromLinear(linear) - (ColorSpaces.LinearToSrgb(linear) * 65535.0), -0.55, 0.55);
        }

        Assert.Equal(0, SixteenBitPixels.FromLinear(float.NaN));
        Assert.Equal(0, SixteenBitPixels.FromLinear(-1f));
        Assert.Equal(ushort.MaxValue, SixteenBitPixels.FromLinear(7f));
    }

    [Fact]
    public void EightBitValues_SurviveWideningAndNarrowing()
    {
        for (var i = 0; i < 256; i++)
        {
            Assert.Equal(i, SixteenBitPixels.ToByte(SixteenBitPixels.FromByte((byte)i)));
        }

        for (var i = 0; i <= ushort.MaxValue; i++)
        {
            Assert.Equal((int)Math.Round(i * 255 / 65535.0, MidpointRounding.AwayFromZero), SixteenBitPixels.ToByte((ushort)i));
        }
    }

    [Fact]
    public void ToEightBit_PremultipliesAndKeepsGrayGray()
    {
        var color = SixteenBitPixels.ToEightBit(Rgba([65535, 32768, 0, 32768], [1000, 2000, 3000, 65535]));
        Assert.Equal(PixelFormatKind.Bgra8Premultiplied, color.Format);
        Assert.Equal([0, 64, 128, 128, 12, 8, 4, 255], color.Pixels);

        var gray = SixteenBitPixels.ToEightBit(Gray(0, 32768, 65535));
        Assert.Equal(PixelFormatKind.Gray8, gray.Format);
        Assert.Equal([0, 128, 255], gray.Pixels);

        var other = ImageFrameBuffer.CreateFilled(2, 2, 1, 2, 3, 255);
        Assert.Same(other, SixteenBitPixels.ToEightBit(other));
    }

    [Fact]
    public void CompositeOver_KeepsUncoveredPixels_AndMatchesTheEightBitBlend()
    {
        var frame = Rgba([12345, 23456, 34567, 65535], [12345, 23456, 34567, 65535], [40000, 100, 9, 65535], [40000, 100, 9, 20000]);
        var markup = ImageFrameBuffer.Create(4, 1, PixelFormatKind.Bgra8Premultiplied);
        ((ReadOnlySpan<byte>)[0, 0, 0, 0, 0, 0, 255, 255, 0, 0, 128, 128, 0, 0, 0, 0]).CopyTo(markup.Pixels);

        var result = SixteenBitPixels.CompositeOver(frame, markup);
        var values = Values(result);

        Assert.Equal([12345, 23456, 34567, 65535], values[..4]);
        Assert.Equal([65535, 0, 0, 65535], values[4..8]);
        Assert.InRange(values[8], 65535 * (128 + (127 * 40000 / 65535.0)) / 255 - 1, 65535 * (128 + (127 * 40000 / 65535.0)) / 255 + 1);
        Assert.InRange(values[9], 49, 51);
        Assert.Equal(65535, values[11]);
        Assert.Equal([40000, 100, 9, 20000], values[12..]);
        Assert.Equal(12345, Values(frame)[4]); // the source is untouched
    }

    [Fact]
    public void CompositeOver_TransparentPixel_BecomesTheMarkup()
    {
        var markup = ImageFrameBuffer.Create(1, 1, PixelFormatKind.Bgra8Premultiplied);
        ((ReadOnlySpan<byte>)[0, 0, 128, 128]).CopyTo(markup.Pixels);

        var values = Values(SixteenBitPixels.CompositeOver(Rgba([0, 0, 0, 0]), markup));

        Assert.Equal([65535, 0, 0, 128 * 257], values);
    }

    [Fact]
    public void CompositeOver_Gray_BecomesColour()
    {
        var markup = ImageFrameBuffer.Create(2, 1, PixelFormatKind.Bgra8Premultiplied);
        ((ReadOnlySpan<byte>)[0, 0, 255, 255]).CopyTo(markup.Pixels);

        var result = SixteenBitPixels.CompositeOver(Gray(5000, 777), markup);

        Assert.Equal(PixelFormatKind.Rgba16Straight, result.Format);
        Assert.Equal([65535, 0, 0, 65535, 777, 777, 777, 65535], Values(result));
    }

    [Fact]
    public void CompositeOver_RejectsWrongFormatsAndSizes()
    {
        var frame = Gray(1, 2);
        Assert.Throws<ArgumentException>(() => SixteenBitPixels.CompositeOver(frame, ImageFrameBuffer.Create(1, 1, PixelFormatKind.Bgra8Premultiplied)));
        Assert.Throws<ArgumentException>(() => SixteenBitPixels.CompositeOver(frame, ImageFrameBuffer.Create(2, 1, PixelFormatKind.Bgra8Straight)));
        Assert.Throws<ArgumentException>(() => SixteenBitPixels.CompositeOver(ImageFrameBuffer.Create(2, 1, PixelFormatKind.Gray8), ImageFrameBuffer.Create(2, 1, PixelFormatKind.Bgra8Premultiplied)));
    }

    [Theory]
    [InlineData(PixelFormatKind.Gray16)]
    [InlineData(PixelFormatKind.Rgba16Straight)]
    public async Task Adjustments_KeepSixteenBits(PixelFormatKind format)
    {
        var frame = Ramp(format, 128, 32);
        var stack = GpuAdjustmentStack.Identity with { Exposure = 0.5f };
        var linear = ImageFrameBuffer.Create(128, 32, PixelFormatKind.Rgba32Float);
        var floats = MemoryMarshal.Cast<byte, float>(linear.Pixels.AsSpan());
        for (var i = 0; i < 4096; i++)
        {
            floats[i * 4] = floats[(i * 4) + 1] = floats[(i * 4) + 2] = SixteenBitPixels.ToLinear((ushort)(i * 16));
            floats[(i * 4) + 3] = 1f;
        }

        var processor = new CpuImageAdjustmentProcessor();
        var result = await processor.ApplyAsync(frame, stack, null, 1.0, TestContext.Current.CancellationToken);
        var reference = await processor.ApplyAsync(linear, stack, null, 1.0, TestContext.Current.CancellationToken);

        Assert.Equal(PixelFormatKind.Rgba16Straight, result.Format);
        var values = Values(result);
        var expected = MemoryMarshal.Cast<byte, float>(reference.Pixels.AsSpan());
        for (var i = 0; i < values.Length; i++)
        {
            Assert.InRange(values[i] - ((i % 4 == 3 ? 1.0 : ColorSpaces.LinearToSrgb(Math.Min(1f, expected[i]))) * 65535.0), -1.0, 1.0);
        }

        Assert.True(values.Where((_, i) => i % 4 == 0).Distinct().Count() > 3000);
    }

    [Theory]
    [InlineData(PixelFormatKind.Gray16)]
    [InlineData(PixelFormatKind.Rgba16Straight)]
    public void Histogram_OfAWhiteImage_HasNothingAboveSdrWhite(PixelFormatKind format)
    {
        var frame = ImageFrameBuffer.Create(8, 8, format);
        frame.Pixels.AsSpan().Fill(0xFF);

        var histogram = ImageHistogram.Compute(frame, TestContext.Current.CancellationToken);

        Assert.Equal(64, histogram.PixelCount);
        Assert.Equal(64, histogram.Luminance[255]);
        Assert.Equal((0L, 0L, 0L, 0L), (histogram.RedAboveOne, histogram.GreenAboveOne, histogram.BlueAboveOne, histogram.LuminanceAboveOne));
    }

    [Fact]
    public void Histogram_MatchesTheEightBitRendition()
    {
        var frame = Ramp(PixelFormatKind.Rgba16Straight, 128, 32);
        var wide = ImageHistogram.Compute(frame, TestContext.Current.CancellationToken);
        var narrow = ImageHistogram.Compute(SixteenBitPixels.ToEightBit(frame), TestContext.Current.CancellationToken);
        Assert.Equal(narrow.Red, wide.Red);
        Assert.Equal(narrow.Blue, wide.Blue);
    }

    private static ImageFrameBuffer Ramp(PixelFormatKind format, int width, int height)
    {
        var frame = ImageFrameBuffer.Create(width, height, format);
        var values = MemoryMarshal.Cast<byte, ushort>(frame.Pixels.AsSpan());
        for (var i = 0; i < width * height; i++)
        {
            if (format == PixelFormatKind.Gray16)
            {
                values[i] = (ushort)(i * 16);
            }
            else
            {
                values[i * 4] = values[(i * 4) + 1] = values[(i * 4) + 2] = (ushort)(i * 16);
                values[(i * 4) + 3] = ushort.MaxValue;
            }
        }

        return frame;
    }

    private static ImageFrameBuffer Rgba(params ushort[][] pixels)
    {
        var frame = ImageFrameBuffer.Create(pixels.Length, 1, PixelFormatKind.Rgba16Straight);
        pixels.SelectMany(p => p).ToArray().CopyTo(MemoryMarshal.Cast<byte, ushort>(frame.Pixels.AsSpan()));
        return frame;
    }

    private static ImageFrameBuffer Gray(params ushort[] values)
    {
        var frame = ImageFrameBuffer.Create(values.Length, 1, PixelFormatKind.Gray16);
        values.CopyTo(MemoryMarshal.Cast<byte, ushort>(frame.Pixels.AsSpan()));
        return frame;
    }

    private static int[] Values(ImageFrameBuffer frame) => MemoryMarshal.Cast<byte, ushort>(frame.Pixels.AsSpan()).ToArray().Select(v => (int)v).ToArray();
}
