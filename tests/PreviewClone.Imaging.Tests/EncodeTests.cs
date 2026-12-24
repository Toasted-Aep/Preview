using System.Runtime.InteropServices;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Documents;
using PreviewClone.Imaging.Codecs;
using PreviewClone.Imaging.Tests.TestSupport;

namespace PreviewClone.Imaging.Tests;

public sealed class EncodeTests
{
    public static TheoryData<string, double> RoundTripFormats => new()
    {
        { WellKnownFormatIds.Png, 0.0 },
        { WellKnownFormatIds.Tiff, 0.0 },
        { WellKnownFormatIds.Bmp, 0.0 },
        { WellKnownFormatIds.Tga, 0.0 },
        { WellKnownFormatIds.Psd, 0.0 },
        { WellKnownFormatIds.Ico, 0.0 },
        { WellKnownFormatIds.OpenExr, 1.0 },
        { WellKnownFormatIds.RadianceHdr, 3.0 },
        { WellKnownFormatIds.Jpeg, 8.0 },
        { WellKnownFormatIds.WebP, 8.0 },
        { WellKnownFormatIds.Jpeg2000, 8.0 },
        { WellKnownFormatIds.JpegXr, 8.0 },
        { WellKnownFormatIds.Heic, 12.0 },
        { WellKnownFormatIds.Gif, 16.0 },
        { WellKnownFormatIds.Dds, 20.0 },
    };

    [Theory]
    [MemberData(nameof(RoundTripFormats))]
    public async Task EncodeThenDecode_RoundTripsEveryEncodableFormat(string formatId, double maxMeanError)
    {
        var descriptor = Fixtures.RequireEncoder(formatId);
        var source = Fixtures.Gradient(32, 24);

        var bytes = await Fixtures.EncodeAsync(new ImageEncodeOptions(formatId, Quality: 0.95), source);
        var decoded = await Fixtures.DecodeAsync(bytes, descriptor.DefaultExtension);

        Assert.Equal(formatId, decoded.Format.Id);
        var frame = decoded.Frames[0];
        Assert.Equal((32, 24), (frame.Width, frame.Height));
        var error = Fixtures.MeanAbsoluteError(source, frame);
        Assert.True(error <= maxMeanError + 0.01, $"{formatId}: mean absolute error {error:0.###} exceeds {maxMeanError}.");
    }

    [Fact]
    public async Task Encode_OpenExr_KeepsHdrValuesAboveOne()
    {
        Fixtures.RequireEncoder(WellKnownFormatIds.OpenExr);
        var hdr = await Fixtures.DecodeAsync(Fixtures.Encode(Fixtures.LinearFloat(3, 3, 6f, 1.5f, 0.1f), ImageMagick.MagickFormat.Exr));

        var bytes = await Fixtures.EncodeAsync(new ImageEncodeOptions(WellKnownFormatIds.OpenExr, BitDepth: 16), hdr.Frames[0]);
        var again = await Fixtures.DecodeAsync(bytes);

        var (r, g, b, _) = Fixtures.PixelLinear(again.Frames[0], 1, 1);
        Assert.InRange(r, 5.98f, 6.02f);
        Assert.InRange(g, 1.49f, 1.51f);
        Assert.InRange(b, 0.099f, 0.101f);
        Assert.Equal(PixelFormatKind.Rgba16Float, again.Frames[0].Format); // OpenEXR is written as half float
    }

    [Fact]
    public async Task Encode_WithoutAlpha_FlattensOverWhite()
    {
        var transparent = ImageFrameBuffer.Create(4, 4, PixelFormatKind.Bgra8Premultiplied); // all zero = transparent

        var bytes = await Fixtures.EncodeAsync(new ImageEncodeOptions(WellKnownFormatIds.Png, IncludeAlpha: false), transparent);
        var decoded = await Fixtures.DecodeAsync(bytes);

        Assert.False(decoded.HasAlpha);
        Assert.Equal((255, 255, 255, 255), Fixtures.Pixel(decoded.Frames[0], 2, 2));
    }

    [Fact]
    public async Task Encode_KeepsAlphaAndResolution()
    {
        var frame = ImageFrameBuffer.CreateFilled(4, 4, 0, 0, 128, 128); // premultiplied half-transparent red

        var bytes = await Fixtures.EncodeAsync(new ImageEncodeOptions(WellKnownFormatIds.Png, DpiX: 300, DpiY: 300), frame);
        var decoded = await Fixtures.DecodeAsync(bytes);

        Assert.True(decoded.HasAlpha);
        Assert.InRange(decoded.Frames[0].DpiX, 299.5, 300.5);
        Assert.InRange(decoded.Frames[0].DpiY, 299.5, 300.5);
        var (_, _, r, a) = Fixtures.Pixel(decoded.Frames[0], 1, 1);
        Assert.Equal(128, a);
        Assert.InRange(r, 127, 129);
    }

    [Fact]
    public async Task Encode_JpegQuality_ChangesTheFileSize()
    {
        var source = Fixtures.Gradient(96, 64);

        var low = await Fixtures.EncodeAsync(new ImageEncodeOptions(WellKnownFormatIds.Jpeg, Quality: 0.2), source);
        var high = await Fixtures.EncodeAsync(new ImageEncodeOptions(WellKnownFormatIds.Jpeg, Quality: 0.98), source);

        Assert.True(low.Length < high.Length, $"q=0.2 gave {low.Length} bytes, q=0.98 gave {high.Length} bytes.");
    }

    [Theory]
    [InlineData(WellKnownFormatIds.Png)]
    [InlineData(WellKnownFormatIds.Jpeg)]
    [InlineData(WellKnownFormatIds.Tiff)]
    public async Task EstimateEncodedSize_IsWithinTenPercentOfTheActualFile(string formatId)
    {
        var source = Fixtures.Gradient(64, 48);
        var options = new ImageEncodeOptions(formatId, Quality: 0.8);

        var estimate = await Fixtures.Registry.EstimateEncodedSizeAsync([source], options, TestContext.Current.CancellationToken);
        var actual = (await Fixtures.EncodeAsync(options, source)).Length;

        Assert.InRange(estimate, actual * 0.9, actual * 1.1);
    }

    [Fact]
    public async Task Encode_UnknownOrDecodeOnlyFormat_IsRejected()
    {
        var frame = Fixtures.Gradient(2, 2);

        await Assert.ThrowsAsync<NotSupportedException>(() => Fixtures.EncodeAsync(new ImageEncodeOptions(WellKnownFormatIds.Raw), frame));
        await Assert.ThrowsAsync<NotSupportedException>(() => Fixtures.EncodeAsync(new ImageEncodeOptions(WellKnownFormatIds.Pdf), frame));
    }

    /// <summary>A floating-point picture has more tones than 8 bits hold: every 16-bit file has to get them, also below the merged PSD image.</summary>
    [Theory]
    [InlineData(WellKnownFormatIds.Psd, PixelFormatKind.Rgba16Float, 1f)]
    [InlineData(WellKnownFormatIds.Psd, PixelFormatKind.Rgba32Float, 1f)]
    [InlineData(WellKnownFormatIds.Psd, PixelFormatKind.Rgba32Float, 0.5f)]
    [InlineData(WellKnownFormatIds.Jpeg2000, PixelFormatKind.Rgba16Float, 1f)]
    [InlineData(WellKnownFormatIds.Jpeg2000, PixelFormatKind.Rgba32Float, 0.5f)]
    [InlineData(WellKnownFormatIds.Png, PixelFormatKind.Rgba16Float, 1f)]
    [InlineData(WellKnownFormatIds.Png, PixelFormatKind.Rgba32Float, 0.5f)]
    public async Task Encode_FloatPicture_KeepsSixteenBitTones(string formatId, PixelFormatKind format, float alpha)
    {
        const int Size = 40;
        static float Linear(int i) => i / 1600f;
        var frame = ImageFrameBuffer.Create(Size, Size, format);
        for (var i = 0; i < Size * Size; i++)
        {
            for (var c = 0; c < 4; c++)
            {
                var value = c == 3 ? alpha : Linear(i) * alpha; // premultiplied
                if (format == PixelFormatKind.Rgba16Float)
                {
                    MemoryMarshal.Cast<byte, Half>(frame.Pixels.AsSpan())[(i * 4) + c] = (Half)value;
                }
                else
                {
                    MemoryMarshal.Cast<byte, float>(frame.Pixels.AsSpan())[(i * 4) + c] = value;
                }
            }
        }

        using var file = new MemoryStream();
        await Fixtures.Registry.EncodeAsync([frame], file, new ImageEncodeOptions(formatId, 1.0, BitDepth: 16), TestContext.Current.CancellationToken);
        file.Position = 0;
        var decoded = await Fixtures.Registry.DecodeAsync(file, null, TestContext.Current.CancellationToken);

        var saved = decoded.Frames[0];
        Assert.Equal(PixelFormatKind.Rgba16Straight, saved.Format);
        var tones = new HashSet<ushort>();
        for (var i = 0; i < Size * Size; i++)
        {
            var linear = Linear(i);
            var expected = linear <= 0.0031308 ? linear * 12.92 : (1.055 * Math.Pow(linear, 1 / 2.4)) - 0.055;
            var actual = MemoryMarshal.Cast<byte, ushort>(saved.Pixels.AsSpan())[i * 4];
            tones.Add(actual);
            Assert.Equal(expected, actual / 65535.0, 0.001);
        }

        Assert.True(tones.Count > 1400, $"Only {tones.Count} of 1600 tones were written.");
    }

    /// <summary>ImageMagick writes JPEG 2000 files without their colour profile: an Adobe RGB picture got duller with a save.</summary>
    [Theory]
    [InlineData(8, 255)]
    [InlineData(8, 90)]
    [InlineData(16, 255)]
    public async Task Encode_Jpeg2000_KeepsTheColourProfile(int bits, byte alpha)
    {
        var icc = ImageMagick.ColorProfiles.AdobeRGB1998.ToByteArray();
        var frame = ImageFrameBuffer.Create(40, 30, PixelFormatKind.Rgba16Straight);
        var values = MemoryMarshal.Cast<byte, ushort>(frame.Pixels.AsSpan());
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = i % 4 == 3 ? (ushort)(alpha * 257) : (ushort)(i * 13);
        }

        async Task<DecodedImage> RoundTripAsync(ColorProfileInfo? profile)
        {
            using var file = new MemoryStream();
            await Fixtures.Registry.EncodeAsync([frame], file, new ImageEncodeOptions(WellKnownFormatIds.Jpeg2000, 1.0, BitDepth: bits, Profile: profile), TestContext.Current.CancellationToken);
            file.Position = 0;
            return await Fixtures.Registry.DecodeAsync(file, null, TestContext.Current.CancellationToken);
        }

        var saved = await RoundTripAsync(new ColorProfileInfo("Adobe RGB (1998)", ColorSpaceKind.AdobeRgb, icc));
        var plain = await RoundTripAsync(null);

        Assert.Equal(icc, saved.Profile.IccProfile);
        Assert.False(plain.Profile.HasEmbeddedProfile);
        Assert.Equal(alpha < 255, saved.HasAlpha);
        Assert.Equal(plain.Frames[0].Format, saved.Frames[0].Format);
        Assert.Equal(plain.Frames[0].Pixels, saved.Frames[0].Pixels);
    }
}
