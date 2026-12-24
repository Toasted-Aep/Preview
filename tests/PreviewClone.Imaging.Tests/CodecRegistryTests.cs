using System.Runtime.InteropServices;
using ImageMagick;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Imaging.Tests.TestSupport;

namespace PreviewClone.Imaging.Tests;

public sealed class CodecRegistryTests
{
    public static TheoryData<string, string> Signatures => new()
    {
        { "FFD8FFE000104A464946", WellKnownFormatIds.Jpeg },
        { "89504E470D0A1A0A0000000D49484452", WellKnownFormatIds.Png },
        { "474946383961", WellKnownFormatIds.Gif },
        { "424D3600000000000000360000002800000010000000", WellKnownFormatIds.Bmp },
        { "49492A0008000000", WellKnownFormatIds.Tiff },
        { "4D4D002A00000008", WellKnownFormatIds.Tiff },
        { "49492A00100000004352020000000000", WellKnownFormatIds.Raw },
        { "524946462400000057454250565038", WellKnownFormatIds.WebP },
        { "000000186674797068656963000000006D696631", WellKnownFormatIds.Heic },
        { "0000000C6A5020200D0A870A", WellKnownFormatIds.Jpeg2000 },
        { "FF4FFF51", WellKnownFormatIds.Jpeg2000 },
        { "762F3101", WellKnownFormatIds.OpenExr },
        { "233F52414449414E43450A", WellKnownFormatIds.RadianceHdr },
        { "38425053000100000000", WellKnownFormatIds.Psd },
        { "444453207C000000", WellKnownFormatIds.Dds },
        { "4949BC01", WellKnownFormatIds.JpegXr },
        { "00000100010010100000010020006804000016000000", WellKnownFormatIds.Ico },
        { "000002000000000000000000100010002008", WellKnownFormatIds.Tga },
    };

    [Theory]
    [MemberData(nameof(Signatures))]
    public void Sniff_RecognisesEveryMagicNumber(string hex, string expectedId)
    {
        var header = Convert.FromHexString(hex);

        Assert.Equal(expectedId, Fixtures.Registry.Sniff(header)?.Id);
    }

    [Fact]
    public void Sniff_RejectsUnknownData()
    {
        Assert.Null(Fixtures.Registry.Sniff("Hello, world! This is not an image."u8));
        Assert.Null(Fixtures.Registry.Sniff([]));
    }

    [Fact]
    public void Formats_CoverEveryImageFormatWithTiers()
    {
        var formats = Fixtures.Registry.Formats;
        var expected = WellKnownFormatIds.All.Where(id => id != WellKnownFormatIds.Pdf).ToHashSet();

        Assert.Equal(expected, formats.Select(f => f.Id).ToHashSet());
        Assert.All(new[] { WellKnownFormatIds.Jpeg, WellKnownFormatIds.Png, WellKnownFormatIds.Tiff, WellKnownFormatIds.Heic, WellKnownFormatIds.WebP, WellKnownFormatIds.Jpeg2000, WellKnownFormatIds.OpenExr },
            id => Assert.Equal(CodecTier.Standard, formats.Single(f => f.Id == id).Tier));
        Assert.All(new[] { WellKnownFormatIds.Gif, WellKnownFormatIds.Ico, WellKnownFormatIds.Bmp, WellKnownFormatIds.Psd, WellKnownFormatIds.Tga, WellKnownFormatIds.RadianceHdr, WellKnownFormatIds.JpegXr, WellKnownFormatIds.Dds, WellKnownFormatIds.Raw },
            id => Assert.Equal(CodecTier.Extended, formats.Single(f => f.Id == id).Tier));
        var raw = formats.Single(f => f.Id == WellKnownFormatIds.Raw);
        Assert.False(raw.CanEncode);
        Assert.True(formats.Single(f => f.Id == WellKnownFormatIds.Png).CanEncode);
        Assert.True(formats.Single(f => f.Id == WellKnownFormatIds.OpenExr).SupportsHdr);
    }

    [Fact]
    public void FindByExtension_IsCaseInsensitiveAndAcceptsMissingDot()
    {
        Assert.Equal(WellKnownFormatIds.Jpeg, Fixtures.Registry.FindByExtension(".JPG")?.Id);
        Assert.Equal(WellKnownFormatIds.Tiff, Fixtures.Registry.FindByExtension("tif")?.Id);
        Assert.Equal(WellKnownFormatIds.Raw, Fixtures.Registry.FindByExtension(".NEF")?.Id);
        Assert.Null(Fixtures.Registry.FindByExtension(".pdf"));
    }

    [Fact]
    public void ResolveFormat_RawExtensionBeatsTiffSignature_AndContentBeatsWrongExtension()
    {
        var tiffHeader = Convert.FromHexString("49492A0008000000");
        var pngHeader = Convert.FromHexString("89504E470D0A1A0A0000000D49484452");

        Assert.Equal(WellKnownFormatIds.Raw, Fixtures.Registry.ResolveFormat(tiffHeader, "photo.nef")?.Id);
        Assert.Equal(WellKnownFormatIds.Png, Fixtures.Registry.ResolveFormat(pngHeader, "mislabelled.jpg")?.Id);
        Assert.Equal(WellKnownFormatIds.Tga, Fixtures.Registry.ResolveFormat([1, 2, 3, 4], ".tga")?.Id);
    }

    [Fact]
    public async Task Decode_PngWithAlpha_IsPremultipliedAndReportsAlpha()
    {
        using var image = new MagickImage(new MagickColor(65535f, 0f, 0f, 32768f), 4, 4);
        var png = Fixtures.Encode(image, MagickFormat.Png32);

        var decoded = await Fixtures.DecodeAsync(png);

        Assert.Equal(WellKnownFormatIds.Png, decoded.Format.Id);
        Assert.True(decoded.HasAlpha);
        Assert.False(decoded.IsHdr);
        var frame = Assert.Single(decoded.Frames);
        Assert.Equal(PixelFormatKind.Bgra8Premultiplied, frame.Format);
        var (b, g, r, a) = Fixtures.Pixel(frame, 1, 1);
        Assert.InRange(a, 127, 129);
        Assert.InRange(r, a - 1, a + 1); // premultiplied: red == alpha for pure red
        Assert.Equal(0, g);
        Assert.Equal(0, b);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public async Task Decode_JpegExifOrientation_IsNormalisedUpright(int tag)
    {
        const int Width = 32, Height = 16, Block = 8;
        var orientation = ExifOrientationExtensions.FromTagValue(tag);

        // Put the marker in the stored corner that the orientation maps to the visual top-left.
        var (cx, cy) = new[] { (0, 0), (Width - 1, 0), (0, Height - 1), (Width - 1, Height - 1) }
            .Single(c => orientation.MapStoredPixel(c.Item1, c.Item2, Width, Height) == (0, 0));
        var stored = Fixtures.Marker(Width, Height, cx == 0 ? 0 : Width - Block, cy == 0 ? 0 : Height - Block, Block);
        using var magick = Fixtures.ToMagick(stored, keepAlpha: false);
        magick.Quality = 95;
        var jpeg = Fixtures.InsertExifOrientation(Fixtures.Encode(magick, MagickFormat.Jpeg), tag);

        var decoded = await Fixtures.DecodeAsync(jpeg, ".jpg");

        Assert.Equal(orientation, decoded.OriginalOrientation);
        var frame = Assert.Single(decoded.Frames);
        Assert.Equal(orientation.GetNormalizedSize(Width, Height), (frame.Width, frame.Height));
        var marker = Fixtures.Pixel(frame, 2, 2);
        Assert.True(marker.R > 200 && marker.G < 70 && marker.B < 70, $"Expected red at the visual top-left, got {marker}.");
        var far = Fixtures.Pixel(frame, frame.Width - 3, frame.Height - 3);
        Assert.True(far.R > 200 && far.G > 200 && far.B > 200, $"Expected white at the visual bottom-right, got {far}.");
    }

    [Fact]
    public async Task Decode_AnimatedGif_CoalescesFramesWithDelays()
    {
        using var images = new MagickImageCollection();
        var first = new MagickImage(MagickColors.Red, 8, 8) { AnimationDelay = 10, GifDisposeMethod = GifDisposeMethod.None };
        first.Page = new MagickGeometry(0, 0, 8, 8);
        var second = new MagickImage(MagickColors.Blue, 4, 4) { AnimationDelay = 20, GifDisposeMethod = GifDisposeMethod.None };
        second.Page = new MagickGeometry(4, 4, 8, 8);
        var third = new MagickImage(MagickColors.Lime, 2, 2) { AnimationDelay = 30, GifDisposeMethod = GifDisposeMethod.None };
        third.Page = new MagickGeometry(0, 0, 8, 8);
        images.Add(first);
        images.Add(second);
        images.Add(third);
        var gif = Fixtures.Encode(images, MagickFormat.Gif);

        var decoded = await Fixtures.DecodeAsync(gif);

        Assert.Equal(3, decoded.Frames.Count);
        Assert.All(decoded.Frames, f => Assert.Equal((8, 8), (f.Width, f.Height)));
        Assert.Equal(new TimeSpan?[] { TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(300) }, decoded.Frames.Select(f => f.FrameDelay));
        Assert.Equal((0, 0, 255, 255), Fixtures.Pixel(decoded.Frames[1], 0, 0)); // red kept from frame 1
        Assert.Equal((255, 0, 0, 255), Fixtures.Pixel(decoded.Frames[1], 5, 5)); // blue patch
        Assert.Equal((0, 255, 0, 255), Fixtures.Pixel(decoded.Frames[2], 1, 1)); // green patch
        Assert.Equal((255, 0, 0, 255), Fixtures.Pixel(decoded.Frames[2], 6, 6)); // blue still there
        Assert.Equal((0, 0, 255, 255), Fixtures.Pixel(decoded.Frames[2], 7, 0)); // red still there
    }

    [Fact]
    public async Task Decode_MultiPageTiff_ReturnsEveryPage()
    {
        using var pages = new MagickImageCollection();
        pages.Add(new MagickImage(MagickColors.Red, 6, 4));
        pages.Add(new MagickImage(MagickColors.Blue, 3, 5));
        var tiff = Fixtures.Encode(pages, MagickFormat.Tiff);

        var decoded = await Fixtures.DecodeAsync(tiff);

        Assert.Equal(WellKnownFormatIds.Tiff, decoded.Format.Id);
        Assert.Equal(2, decoded.Frames.Count);
        Assert.Equal((6, 4), (decoded.Frames[0].Width, decoded.Frames[0].Height));
        Assert.Equal((3, 5), (decoded.Frames[1].Width, decoded.Frames[1].Height));
        Assert.Equal((0, 0, 255, 255), Fixtures.Pixel(decoded.Frames[0], 2, 2));
        Assert.Equal((255, 0, 0, 255), Fixtures.Pixel(decoded.Frames[1], 1, 1));
    }

    [Fact]
    public async Task Decode_Icon_ReturnsEverySizeLargestFirst()
    {
        using var sizes = new MagickImageCollection();
        sizes.Add(new MagickImage(MagickColors.Red, 16, 16));
        sizes.Add(new MagickImage(MagickColors.Lime, 48, 48));
        sizes.Add(new MagickImage(MagickColors.Blue, 32, 32));
        var ico = Fixtures.Encode(sizes, MagickFormat.Ico);

        var decoded = await Fixtures.DecodeAsync(ico);

        Assert.Equal(WellKnownFormatIds.Ico, decoded.Format.Id);
        Assert.Equal(new[] { 48, 32, 16 }, decoded.Frames.Select(f => f.Width));
        Assert.Equal((0, 255, 0, 255), Fixtures.Pixel(decoded.Frames[0], 10, 10));
    }

    [Fact]
    public async Task Decode_SixteenBitPng_KeepsTheEncodedValues()
    {
        using var image = new MagickImage(new MagickColor(32896f, 16448f, 49344f), 4, 4) { Depth = 16 };
        var png = Fixtures.Encode(image, MagickFormat.Png48);
        Assert.Equal(16, png[24]); // IHDR bit depth

        var decoded = await Fixtures.DecodeAsync(png);

        Assert.False(decoded.IsHdr);
        Assert.Equal(PixelFormatKind.Rgba16Straight, decoded.Frames[0].Format);
        Assert.Equal<ushort>([32896, 16448, 49344, 65535], MemoryMarshal.Cast<byte, ushort>(decoded.Frames[0].GetPixel(2, 2)).ToArray());
        Assert.Equal((192, 64, 128, 255), Fixtures.Pixel(decoded.Frames[0], 2, 2));
    }

    [Fact]
    public async Task Decode_OpenExr_PreservesValuesAboveOne()
    {
        using var image = Fixtures.LinearFloat(4, 4, 4.0f, 0.5f, 0.25f);
        var exr = Fixtures.Encode(image, MagickFormat.Exr);

        var decoded = await Fixtures.DecodeAsync(exr);

        Assert.Equal(WellKnownFormatIds.OpenExr, decoded.Format.Id);
        Assert.True(decoded.IsHdr);
        Assert.InRange(decoded.PeakHeadroom, 3.9, 4.1);
        Assert.Equal(ColorSpaceKind.LinearScRgb, decoded.Profile.Kind);
        var frame = decoded.Frames[0];
        Assert.True(frame.Format.IsFloatingPoint());
        var (r, g, b, a) = Fixtures.PixelLinear(frame, 1, 1);
        Assert.InRange(r, 3.98f, 4.02f);
        Assert.InRange(g, 0.49f, 0.51f);
        Assert.InRange(b, 0.24f, 0.26f);
        Assert.Equal(1f, a);
    }

    [Fact]
    public async Task Decode_RadianceHdr_PreservesValuesAboveOne()
    {
        using var image = Fixtures.LinearFloat(4, 4, 2.5f, 1.0f, 0.125f);
        var hdr = Fixtures.Encode(image, MagickFormat.Hdr);

        var decoded = await Fixtures.DecodeAsync(hdr);

        Assert.Equal(WellKnownFormatIds.RadianceHdr, decoded.Format.Id);
        Assert.True(decoded.IsHdr);
        var (r, g, b, _) = Fixtures.PixelLinear(decoded.Frames[0], 0, 0);
        Assert.InRange(r, 2.45f, 2.56f);
        Assert.InRange(g, 0.97f, 1.03f);
        Assert.InRange(b, 0.11f, 0.14f);
    }

    [Fact]
    public async Task Decode_Psd_UsesTheComposite()
    {
        var source = Fixtures.Gradient(12, 9);
        using var magick = Fixtures.ToMagick(source, keepAlpha: false);
        var psd = Fixtures.Encode(magick, MagickFormat.Psd);

        var decoded = await Fixtures.DecodeAsync(psd);

        Assert.Equal(WellKnownFormatIds.Psd, decoded.Format.Id);
        var frame = Assert.Single(decoded.Frames);

        // Magick.NET writes this PSD with 16 bits per channel, and they are kept.
        Assert.Equal(PixelFormatKind.Rgba16Straight, frame.Format);
        Assert.True(source.ContentEquals(SixteenBitPixels.ToEightBit(frame)), "PSD composite pixels differ from the source.");
    }

    [Fact]
    public async Task Decode_Tga_LandsUpright()
    {
        var source = Fixtures.Marker(10, 6, 0, 0, 3);
        using var magick = Fixtures.ToMagick(source, keepAlpha: false);
        var tga = Fixtures.Encode(magick, MagickFormat.Tga);

        var decoded = await Fixtures.DecodeAsync(tga, "picture.tga");

        Assert.Equal(WellKnownFormatIds.Tga, decoded.Format.Id);
        var frame = Assert.Single(decoded.Frames);
        Assert.Equal((10, 6), (frame.Width, frame.Height));
        Assert.Equal((0, 0, 255, 255), Fixtures.Pixel(frame, 1, 1));
        Assert.Equal((255, 255, 255, 255), Fixtures.Pixel(frame, 9, 5));
    }

    [Fact]
    public async Task Decode_PrefersWicForStandardFormats_AndMagickForExtendedOnes()
    {
        if (!Fixtures.Registry.HasWicDecoder(WellKnownFormatIds.Png))
        {
            Assert.Skip("Windows Imaging Component has no PNG decoder on this machine.");
        }

        var png = await Fixtures.EncodeAsync(new ImageEncodeOptions(WellKnownFormatIds.Png), Fixtures.Gradient(4, 4));
        using var tgaSource = Fixtures.ToMagick(Fixtures.Gradient(4, 4), keepAlpha: false);
        var tga = Fixtures.Encode(tgaSource, MagickFormat.Tga);

        var pngResult = await Fixtures.Registry.DecodeDetailedAsync(new MemoryStream(png), null, TestContext.Current.CancellationToken);
        var tgaResult = await Fixtures.Registry.DecodeDetailedAsync(new MemoryStream(tga), ".tga", TestContext.Current.CancellationToken);

        Assert.Equal(Codecs.CodecBackend.Wic, pngResult.Backend);
        Assert.Equal(Codecs.CodecBackend.Magick, tgaResult.Backend);
        Assert.Equal(png.LongLength, pngResult.EncodedBytes);
        Assert.False(pngResult.HasGainMap);
    }

    [Fact]
    public async Task Decode_CorruptOrUnknownData_Throws()
    {
        var truncatedPng = Convert.FromHexString("89504E470D0A1A0A0000000D4948445200000010");

        await Assert.ThrowsAsync<InvalidDataException>(() => Fixtures.DecodeAsync(truncatedPng));
        await Assert.ThrowsAsync<NotSupportedException>(() => Fixtures.DecodeAsync("plain text, not an image"u8.ToArray()));
    }
}
