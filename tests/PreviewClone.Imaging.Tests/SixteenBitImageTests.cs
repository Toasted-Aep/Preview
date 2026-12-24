using System.Runtime.InteropServices;
using ImageMagick;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Imaging.Codecs;
using PreviewClone.Imaging.Commands;
using PreviewClone.Imaging.Pixels;
using PreviewClone.Imaging.Subject;
using PreviewClone.Imaging.Tests.TestSupport;
using PreviewClone.Imaging.Transforms;

namespace PreviewClone.Imaging.Tests;

/// <summary>
/// The 16-bit integer formats in the converters, transforms, subject cut-out and both codec back ends. (Whole open, edit and
/// save journeys are covered by <c>SixteenBitSaveTests</c> in the export tests.)
/// </summary>
public sealed class SixteenBitImageTests
{
    private static readonly ImageTransformService Transforms = new();

    [Theory]
    [InlineData(PixelFormatKind.Rgba16Straight)]
    [InlineData(PixelFormatKind.Gray16)]
    public void RotateFlipCrop_MoveWholePixels(PixelFormatKind format)
    {
        var frame = Ramp(format, 37, 23);

        var rotated = Transforms.Rotate90(frame, 1);
        var flipped = Transforms.Flip(frame, FlipAxis.Horizontal);
        var cropped = Transforms.Crop(frame, new PixelRect(5, 6, 10, 9));

        Assert.Equal((23, 37, format), (rotated.Width, rotated.Height, rotated.Format));
        Assert.True(frame.GetPixel(4, 7).SequenceEqual(rotated.GetPixel(23 - 1 - 7, 4)));
        Assert.True(frame.GetPixel(4, 7).SequenceEqual(flipped.GetPixel(37 - 1 - 4, 7)));
        Assert.True(frame.GetPixel(8, 10).SequenceEqual(cropped.GetPixel(3, 4)));
        Assert.True(frame.ContentEquals(Transforms.Rotate90(Transforms.Rotate90(rotated, 1), 2)));
        Assert.True(frame.ContentEquals(Transforms.Flip(Transforms.Flip(frame, FlipAxis.Vertical), FlipAxis.Vertical)));
    }

    [Theory]
    [InlineData(ResampleFilter.Bilinear)]
    [InlineData(ResampleFilter.Bicubic)]
    [InlineData(ResampleFilter.Lanczos)]
    public void Resize_IsAccurateToOneLevel(ResampleFilter filter)
    {
        // The reference filters the same encoded, premultiplied values as 32-bit floats (which the resampler never rounds).
        var frame = Ramp(PixelFormatKind.Rgba16Straight, 61, 47, alpha: i => (ushort)(9000 + (i * 19)));
        var reference = ImageFrameBuffer.Create(61, 47, PixelFormatKind.Rgba32Float);
        var source = Values(frame);
        var floats = MemoryMarshal.Cast<byte, float>(reference.Pixels.AsSpan());
        for (var i = 0; i < source.Length; i += 4)
        {
            var a = source[i + 3] / 65535f;
            (floats[i], floats[i + 1], floats[i + 2], floats[i + 3]) = (source[i] / 65535f * a, source[i + 1] / 65535f * a, source[i + 2] / 65535f * a, a);
        }

        var result = Values(Resampler.Resize(frame, 29, 90, filter));
        var expected = MemoryMarshal.Cast<byte, float>(Resampler.Resize(reference, 29, 90, filter).Pixels.AsSpan());

        for (var i = 0; i < result.Length; i += 4)
        {
            Assert.InRange(result[i + 3] - (expected[i + 3] * 65535f), -1f, 1f);
            for (var c = 0; c < 3; c++)
            {
                Assert.InRange(result[i + c] - (Math.Clamp(expected[i + c] / expected[i + 3], 0f, 1f) * 65535f), -1.5f, 1.5f);
            }
        }
    }

    [Fact]
    public void Resize_Gray_StaysGray()
    {
        var frame = Ramp(PixelFormatKind.Gray16, 64, 64);
        var result = Transforms.Resize(frame, 128, 128, ResampleFilter.Bilinear);
        Assert.Equal(PixelFormatKind.Gray16, result.Format);
        Assert.True(Values(result).Distinct().Count() > 4096);
    }

    [Theory]
    [InlineData(PixelFormatKind.Bgra8Premultiplied)]
    [InlineData(PixelFormatKind.Bgra8Straight)]
    [InlineData(PixelFormatKind.Gray8)]
    public void EightBitFormats_SurviveTheTripThroughSixteenBits(PixelFormatKind format)
    {
        var frame = ImageFrameBuffer.Create(256, 256, format);
        for (var y = 0; y < 256; y++)
        {
            var row = frame.GetRow(y);
            for (var x = 0; x < row.Length; x++)
            {
                // Premultiplied colours never exceed their alpha (here the row number).
                row[x] = format == PixelFormatKind.Gray8 ? (byte)(x ^ y)
                    : x % 4 == 3 ? (byte)y
                    : format == PixelFormatKind.Bgra8Premultiplied ? (byte)((x / 4) * y / 255) : (byte)(x + y);
            }
        }

        var wide = PixelConverter.Convert(frame, PixelFormatKind.Rgba16Straight);

        if (format == PixelFormatKind.Gray8)
        {
            Assert.True(frame.ContentEquals(PixelConverter.Convert(PixelConverter.Convert(frame, PixelFormatKind.Gray16), format)));
            Assert.Equal(PixelConverter.Convert(frame, PixelFormatKind.Bgra8Straight).Pixels, PixelConverter.Convert(wide, PixelFormatKind.Bgra8Straight).Pixels);
        }
        else
        {
            Assert.True(frame.ContentEquals(PixelConverter.Convert(wide, format)));
        }
    }

    [Theory]
    [InlineData(PixelFormatKind.Rgba16Straight)]
    [InlineData(PixelFormatKind.Gray16)]
    public void LinearFloat_RoundTripsExactly(PixelFormatKind format)
    {
        var frame = Ramp(format, 256, 256);
        var linear = PixelConverter.Convert(frame, PixelFormatKind.Rgba32Float);
        Assert.Equal((float)ColorSpaces.SrgbToLinear(100 / 65535.0), MemoryMarshal.Cast<byte, float>(linear.GetPixel(100, 0))[0]);

        var back = Values(PixelConverter.Convert(linear, format));

        // Gray goes through the luminance sum, which may land on the neighbouring level.
        var tolerance = format == PixelFormatKind.Gray16 ? 1 : 0;
        Assert.All(Values(frame).Zip(back), p => Assert.InRange(p.Second - p.First, -tolerance, tolerance));
    }

    [Fact]
    public void Flatten_BlendsOverWhiteAtFullPrecision()
    {
        var frame = ImageFrameBuffer.Create(3, 1, PixelFormatKind.Rgba16Straight);
        ((ReadOnlySpan<ushort>)[1001, 2002, 3003, 65535, 0, 30000, 65535, 32768, 9, 9, 9, 0]).CopyTo(MemoryMarshal.Cast<byte, ushort>(frame.Pixels.AsSpan()));
        Assert.True(PixelAnalysis.HasTransparency(frame));

        var flat = PixelAnalysis.Flatten(frame);

        Assert.False(PixelAnalysis.HasTransparency(flat));
        Assert.Equal<ushort>([1001, 2002, 3003, 65535, 32767, 47767, 65535, 65535, 65535, 65535, 65535, 65535], Values(flat));
    }

    [Theory]
    [InlineData(PixelFormatKind.Rgba16Straight)]
    [InlineData(PixelFormatKind.Gray16)]
    public void ShapedCrop_ClearsOnlyTheOutside(PixelFormatKind format)
    {
        var frame = Ramp(format, 32, 32);
        var source = Values(SixteenBitPixels.ToRgba(frame));

        var result = PixelMasking.ClearOutside(frame, new EllipseSelection(new RectD(0, 0, 32, 32)));

        Assert.Equal(PixelFormatKind.Rgba16Straight, result.Format);
        Assert.Equal<ushort>([0, 0, 0, 0], Values(result)[..4]);
        var center = ((16 * 32) + 16) * 4;
        Assert.Equal(source[center..(center + 4)], Values(result)[center..(center + 4)]);
    }

    [Fact]
    public void ApplyMask_SoftEdges_KeepTheForegroundColour()
    {
        // A dark subject on a light background with a soft matte between them, once at 8 and once at 16 bits.
        const int Size = 96;
        var wide = ImageFrameBuffer.Create(Size, Size, PixelFormatKind.Rgba16Straight);
        var alpha = new byte[Size * Size];
        var values = MemoryMarshal.Cast<byte, ushort>(wide.Pixels.AsSpan());
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                var m = Math.Clamp((x - 40) / 16.0, 0, 1);
                alpha[(y * Size) + x] = (byte)Math.Round(m * 255);
                var p = ((y * Size) + x) * 4;
                values[p] = (ushort)((12001 * m) + (60001 * (1 - m)));
                values[p + 1] = (ushort)((5003 * m) + (58007 * (1 - m)));
                values[p + 2] = (ushort)((30011 * m) + (50021 * (1 - m)));
                values[p + 3] = ushort.MaxValue;
            }
        }

        var mask = new AlphaMask(Size, Size, alpha, VisionTier.CpuFallback);
        var result = SubjectCutout.ApplyMask(wide, mask);
        var narrow = SubjectCutout.ApplyMask(SixteenBitPixels.ToEightBit(wide), mask);

        Assert.Equal(PixelFormatKind.Rgba16Straight, result.Format);
        var pixels = Values(result);
        Assert.Equal<ushort>([0, 0, 0, 0], pixels[..4]);
        Assert.Equal<ushort>([12001, 5003, 30011, 65535], pixels[^4..]);
        for (var x = 44; x < 56; x++)
        {
            var p = ((48 * Size) + x) * 4;
            Assert.Equal(alpha[(48 * Size) + x] * 257, pixels[p + 3]);
            var reference = narrow.GetPixel(x, 48);
            for (var c = 0; c < 3; c++)
            {
                Assert.InRange((pixels[p + c] / 257.0) - (reference[2 - c] * 255.0 / reference[3]), -255.0 / reference[3] - 1, (255.0 / reference[3]) + 1);
            }
        }
    }

    [Theory]
    [InlineData(MagickFormat.Png, WellKnownFormatIds.Png, false)]
    [InlineData(MagickFormat.Png, WellKnownFormatIds.Png, true)]
    [InlineData(MagickFormat.Tiff, WellKnownFormatIds.Tiff, false)]
    [InlineData(MagickFormat.Tiff, WellKnownFormatIds.Tiff, true)]
    public void MagickBackEnd_KeepsSixteenBits(MagickFormat format, string id, bool gray)
    {
        var source = Ramp(gray ? PixelFormatKind.Gray16 : PixelFormatKind.Rgba16Straight, 50, 130);
        using var stream = new MemoryStream();
        MagickCodec.Encode([source], stream, new ImageEncodeOptions(id, 1.0, IncludeAlpha: false, BitDepth: 16), Fixtures.Registry.FindById(id)!, CancellationToken.None);
        using (var check = new MagickImage(stream.ToArray()))
        {
            Assert.Equal(16u, check.Depth);
            Assert.Equal(format, check.Format is MagickFormat.Png48 ? MagickFormat.Png : check.Format);
        }

        var decoded = MagickCodec.Decode(stream.ToArray(), id, null, CancellationToken.None);

        Assert.False(decoded.IsFloatSource);
        Assert.Equal(Values(SixteenBitPixels.ToRgba(source)), Values(SixteenBitPixels.ToRgba(decoded.Frames[0])));
    }

    [Theory]
    [InlineData(WellKnownFormatIds.Jpeg)]
    [InlineData(WellKnownFormatIds.Bmp)]
    [InlineData(WellKnownFormatIds.WebP)]
    [InlineData(WellKnownFormatIds.Gif)]
    [InlineData(WellKnownFormatIds.Tga)]
    [InlineData(WellKnownFormatIds.Ico)]
    public async Task EightBitFormats_WriteBothSixteenBitLayouts(string formatId)
    {
        var descriptor = Fixtures.RequireEncoder(formatId);
        foreach (var format in new[] { PixelFormatKind.Rgba16Straight, PixelFormatKind.Gray16 })
        {
            var frame = ImageFrameBuffer.Create(16, 16, format);
            MemoryMarshal.Cast<byte, ushort>(frame.Pixels.AsSpan()).Fill(100 * 257);
            for (var i = 7; format == PixelFormatKind.Rgba16Straight && i < frame.Pixels.Length; i += 8)
            {
                frame.Pixels[i] = frame.Pixels[i - 1] = 255;
            }

            var bytes = await Fixtures.EncodeAsync(new ImageEncodeOptions(formatId, 1.0, descriptor.SupportsAlpha, BitDepth: 16), frame);
            var decoded = await Fixtures.DecodeAsync(bytes, formatId);

            var (b, g, r, a) = Fixtures.Pixel(decoded.Frames[0], 8, 8);
            Assert.Equal(255, a);
            Assert.All(new[] { b, g, r }, v => Assert.InRange(v, 98, 102));
            Assert.Equal(8, decoded.Frames[0].Format.BitsPerChannel());
        }
    }

    [Fact]
    public async Task GrayFrame_WithAnRgbProfile_IsWrittenAsRgb_SoTheProfileStaysValid()
    {
        var icc = ColorProfiles.SRGB.ToByteArray();
        var source = Ramp(PixelFormatKind.Gray16, 20, 20);

        var bytes = await Fixtures.EncodeAsync(new ImageEncodeOptions(WellKnownFormatIds.Tiff, BitDepth: 16, IncludeAlpha: false, Profile: new ColorProfileInfo("sRGB", ColorSpaceKind.Srgb, icc)), source);

        using var image = new MagickImage(bytes);
        Assert.Equal(icc, image.GetProfile("icc")?.ToByteArray());
        var decoded = await Fixtures.DecodeAsync(bytes);
        Assert.Equal(PixelFormatKind.Rgba16Straight, decoded.Frames[0].Format);
        Assert.Equal(Values(SixteenBitPixels.ToRgba(source)), Values(decoded.Frames[0]));
    }

    [Fact]
    public async Task CmykProfile_IsNotAttachedToRgbPixels()
    {
        var bytes = await Fixtures.EncodeAsync(new ImageEncodeOptions(WellKnownFormatIds.Tiff, Profile: new ColorProfileInfo("SWOP", ColorSpaceKind.Cmyk, ColorProfiles.USWebCoatedSWOP.ToByteArray())), Fixtures.Gradient(8, 8));
        using var image = new MagickImage(bytes);
        Assert.Null(image.GetProfile("icc"));
    }

    [Fact]
    public async Task KeepFrameDepth_WritesEightBitFramesWithEightBits()
    {
        ImageFrameBuffer[] frames = [Fixtures.Gradient(12, 9), Ramp(PixelFormatKind.Rgba16Straight, 12, 9)];

        var kept = await Fixtures.DecodeAsync(await Fixtures.EncodeAsync(new ImageEncodeOptions(WellKnownFormatIds.Tiff, BitDepth: 16) { KeepFrameDepth = true }, frames));
        var chosen = await Fixtures.DecodeAsync(await Fixtures.EncodeAsync(new ImageEncodeOptions(WellKnownFormatIds.Tiff, BitDepth: 16), frames));

        Assert.Equal([8, 16], kept.Frames.Select(f => f.Format.BitsPerChannel()));
        Assert.Equal([16, 16], chosen.Frames.Select(f => f.Format.BitsPerChannel()));
        Assert.Equal(0, Fixtures.MeanAbsoluteError(frames[0], kept.Frames[0]));
        Assert.Equal(0, Fixtures.MeanAbsoluteError(frames[0], chosen.Frames[0]));
    }

    [Fact]
    public async Task OpenExr_FromSixteenBits_IsLinearAndSdr()
    {
        Fixtures.RequireEncoder(WellKnownFormatIds.OpenExr);
        var frame = ImageFrameBuffer.Create(4, 4, PixelFormatKind.Gray16);
        MemoryMarshal.Cast<byte, ushort>(frame.Pixels.AsSpan()).Fill(40001);

        var decoded = await Fixtures.DecodeAsync(await Fixtures.EncodeAsync(new ImageEncodeOptions(WellKnownFormatIds.OpenExr, BitDepth: 16), frame));

        Assert.False(decoded.IsHdr);
        Assert.InRange(Fixtures.PixelLinear(decoded.Frames[0], 1, 1).G, ColorSpaces.SrgbToLinear(40001 / 65535.0) - 0.001, ColorSpaces.SrgbToLinear(40001 / 65535.0) + 0.001);
    }

    private static ImageFrameBuffer Ramp(PixelFormatKind format, int width, int height, Func<int, ushort>? alpha = null)
    {
        var frame = ImageFrameBuffer.Create(width, height, format);
        var values = MemoryMarshal.Cast<byte, ushort>(frame.Pixels.AsSpan());
        for (var i = 0; i < width * height; i++)
        {
            var v = (ushort)(((long)i * 65535 / ((width * height) - 1)));
            if (format == PixelFormatKind.Gray16)
            {
                values[i] = v;
            }
            else
            {
                values[i * 4] = v;
                values[(i * 4) + 1] = (ushort)(65535 - v);
                values[(i * 4) + 2] = (ushort)(i * 811);
                values[(i * 4) + 3] = alpha?.Invoke(i) ?? ushort.MaxValue;
            }
        }

        return frame;
    }

    private static ushort[] Values(ImageFrameBuffer frame) => MemoryMarshal.Cast<byte, ushort>(frame.Pixels.AsSpan()).ToArray();
}
