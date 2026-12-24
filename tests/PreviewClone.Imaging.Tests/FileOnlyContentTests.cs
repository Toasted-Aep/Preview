using ImageMagick;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Documents;
using PreviewClone.Imaging.Codecs;
using PreviewClone.Imaging.Tests.TestSupport;
using static PreviewClone.Imaging.Tests.TestSupport.ContainerFiles;

namespace PreviewClone.Imaging.Tests;

/// <summary>
/// What a file holds besides the picture the App shows. Saving over such a file would remove it for good, so opening the file has
/// to notice it (<see cref="FileOnlyContent"/>); ordinary files must stay free of it, or every photo would be saved as a copy.
/// </summary>
public sealed class FileOnlyContentTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string, FileOnlyContent> Files => new()
    {
        { "psd flat", FileOnlyContent.None },
        { "psd one plain layer", FileOnlyContent.None },
        { "psd transparent, by the App", FileOnlyContent.None },
        { "psd two layers", FileOnlyContent.Layers },
        { "psd two layers, 16 bits", FileOnlyContent.Layers },
        { "psd one layer with a mask", FileOnlyContent.Layers },
        { "psd one text layer", FileOnlyContent.Layers },
        { "psd one half-transparent layer", FileOnlyContent.Layers },
        { "psd one multiplied layer", FileOnlyContent.Layers },
        { "psd one hidden layer", FileOnlyContent.Layers },
        { "psd one layer over the edge", FileOnlyContent.Layers },
        { "psd saved selection", FileOnlyContent.ExtraChannels },
        { "psd layer and saved selection", FileOnlyContent.ExtraChannels },
        { "psd CMYK", FileOnlyContent.PrintColors },
        { "psd 32 bits", FileOnlyContent.FinerValues },
        { "tiff", FileOnlyContent.None },
        { "tiff big-endian", FileOnlyContent.None },
        { "tiff transparent", FileOnlyContent.None },
        { "tiff transparent gray", FileOnlyContent.None },
        { "tiff two pages", FileOnlyContent.None },
        { "tiff 32-bit float", FileOnlyContent.None },
        { "tiff Photoshop layers", FileOnlyContent.Layers },
        { "tiff Photoshop layers, 16 bits", FileOnlyContent.Layers },
        { "tiff Photoshop layers, little-endian", FileOnlyContent.Layers },
        { "tiff Photoshop block without layers", FileOnlyContent.None },
        { "tiff transparency and selection", FileOnlyContent.ExtraChannels },
        { "tiff gray and selection", FileOnlyContent.ExtraChannels },
        { "tiff reduced page", FileOnlyContent.ExtraPictures },
        { "tiff mask page", FileOnlyContent.ExtraPictures },
        { "tiff sub-pictures", FileOnlyContent.ExtraPictures },
        { "tiff ImageJ stack", FileOnlyContent.ExtraPictures },
        { "tiff map", FileOnlyContent.MapPosition },
        { "tiff CMYK", FileOnlyContent.PrintColors },
        { "jpeg", FileOnlyContent.None },
        { "jpeg progressive", FileOnlyContent.None },
        { "jpeg with preview", FileOnlyContent.None },
        { "jpeg with camera data at the end", FileOnlyContent.None },
        { "jpeg Ultra HDR", FileOnlyContent.None },
        { "jpeg second view", FileOnlyContent.ExtraPictures },
        { "jpeg motion photo", FileOnlyContent.Video },
        { "jpeg second view and motion photo", FileOnlyContent.ExtraPictures | FileOnlyContent.Video },
        { "jpeg Ultra HDR motion photo", FileOnlyContent.Video },
        { "jpeg CMYK", FileOnlyContent.PrintColors },
        { "png", FileOnlyContent.None },
        { "png one-frame animation", FileOnlyContent.None },
        { "png animated", FileOnlyContent.Animation },
        { "png Fireworks", FileOnlyContent.Layers },
        { "exr half", FileOnlyContent.None },
        { "exr float", FileOnlyContent.FinerValues },
        { "exr depth", FileOnlyContent.ExtraChannels },
        { "exr render passes", FileOnlyContent.ExtraChannels },
        { "dds", FileOnlyContent.None },
        { "dds mip levels", FileOnlyContent.None },
        { "dds cube map", FileOnlyContent.ExtraPictures },
        { "dds array", FileOnlyContent.ExtraPictures },
        { "gif animated", FileOnlyContent.None },
        { "ico three sizes", FileOnlyContent.None },
        { "webp", FileOnlyContent.None },
        { "jp2", FileOnlyContent.None },
        { "bmp", FileOnlyContent.None },
        { "tga", FileOnlyContent.None },
        { "hdr", FileOnlyContent.None },
        { "jxr", FileOnlyContent.None },
    };

    [Theory]
    [MemberData(nameof(Files))]
    public async Task OpeningAFile_NoticesWhatTheDocumentDoesNotHold(string name, FileOnlyContent expected)
    {
        var (data, extension) = await CreateAsync(name);
        var decoded = await Fixtures.Registry.DecodeAsync(new MemoryStream(data), extension, Ct);
        Assert.Equal(expected, decoded.FileOnlyContent);

        var engine = new Engine.ImageEngine(Fixtures.Registry, new FakeOverlayFactory());
        await using var document = await engine.OpenAsync(new StreamDocumentSource(new MemoryStream(data), "x" + extension), DocumentOpenOptions.Default, Ct);
        Assert.Equal(expected, document.GetPayload<ImageDocState>().FileOnlyContent);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(5, 1)]
    public async Task DdsMipLevels_AreNotFrames(int mips, int frames)
    {
        var decoded = await Fixtures.Registry.DecodeAsync(new MemoryStream(Dds(mips)), ".dds", Ct);
        Assert.Equal(frames, decoded.Frames.Count);
        Assert.Equal((16, 16), (decoded.Frames[0].Width, decoded.Frames[0].Height));
    }

    /// <summary>The TIFF decoder of Windows takes 16-bit floating-point samples for integers: 0.5 became 0.22.</summary>
    [Theory]
    [InlineData(3, false)]
    [InlineData(3, true)]
    [InlineData(4, false)]
    [InlineData(1, true)]
    public async Task HalfFloatTiff_OpensWithItsValues(int samples, bool bigEndian)
    {
        TiffTag[] tags = samples == 4 ? [Shorts(338, bigEndian, 2)] : [Text(285, "1")];
        var file = TiffPages(bigEndian, samples, (ushort)(samples == 1 ? 1 : 2), 16, tags, tags);

        var decoded = await Fixtures.Registry.DecodeAsync(new MemoryStream(file), ".tif", Ct);

        Assert.Equal(2, decoded.Frames.Count);
        var frame = decoded.Frames[1];
        Assert.Equal(PixelFormatKind.Rgba16Float, frame.Format);
        for (var y = 0; y < Height; y++)
        {
            var row = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Half>(frame.GetRowReadOnly(y));
            for (var x = 0; x < Width; x++)
            {
                var first = ((y * Width) + x) * samples;
                var alpha = samples == 4 ? (first + 3) % 97 / 96f : 1f;
                for (var c = 0; c < 3; c++)
                {
                    Assert.Equal((first + (samples == 1 ? 0 : c)) % 97 / 96f * alpha, (float)row[(x * 4) + c], 0.001f);
                }
            }
        }
    }

    /// <summary>The look into the file must never be the reason that a damaged file does not open.</summary>
    [Fact]
    public async Task DamagedFiles_NeverThrow()
    {
        var random = new Random(11);
        foreach (var name in Files.Select(f => f.Data.Item1))
        {
            var (data, extension) = await CreateAsync(name);
            var format = Fixtures.Registry.FindByExtension(extension)!.Id;
            for (var i = 0; i < 300; i++)
            {
                var broken = data[..(i % 3 == 0 ? random.Next(data.Length + 1) : data.Length)];
                for (var k = 0; k < 1 + (i % 6) && broken.Length > 0; k++)
                {
                    var at = random.Next(Math.Min(broken.Length, i % 2 == 0 ? 400 : broken.Length));
                    broken[at] = random.Next(3) switch { 0 => 0xFF, 1 => 0, _ => (byte)random.Next(256) };
                }

                FileContentInspector.Inspect(broken, format, frameCount: 1, hasDecodedGainMap: false);
            }
        }
    }

    private static async Task<(byte[] Data, string Extension)> CreateAsync(string name)
    {
        const string Id = WellKnownFormatIds.Jpeg;
        var extension = "." + name.Split(' ')[0] switch { "tiff" => "tif", "jpeg" => "jpg", var e => e };
        return (name switch
        {
            "psd flat" => Psd(),
            "psd one plain layer" => Psd([new("Background")]),
            "psd transparent, by the App" => await EncodeAsync(WellKnownFormatIds.Psd, alpha: 100),
            "psd two layers" => Psd([new("One"), new("Two")]),
            "psd two layers, 16 bits" => Psd([new("One"), new("Two")], depth: 16, layerBlock: "Lr16"),
            "psd one layer with a mask" => Psd([new("One", Mask: true)]),
            "psd one text layer" => Psd([new("One", ExtraKey: "TySh")]),
            "psd one half-transparent layer" => Psd([new("One", Opacity: 128)]),
            "psd one multiplied layer" => Psd([new("One", Blend: "mul ")]),
            "psd one hidden layer" => Psd([new("One", Hidden: true)]),
            "psd one layer over the edge" => Psd([new("One", Overhang: 5)]),
            "psd saved selection" => Psd(extraChannels: 1, resources: [PsdChannelNames("Alpha 1")]),
            "psd layer and saved selection" => Psd([new("One")], extraChannels: 2, firstExtraIsTransparency: true),
            "psd CMYK" => Psd(mode: 4),
            "psd 32 bits" => Psd(depth: 32),
            "tiff" => Tiff(false, 3, 2),
            "tiff big-endian" => Tiff(true, 3, 2),
            "tiff transparent" => Tiff(false, 4, 2, Shorts(338, false, 2)),
            "tiff transparent gray" => Tiff(false, 2, 1, Shorts(338, false, 2)),
            "tiff two pages" => TiffPages(false, 3, 2, 8, [Text(285, "1")], [Text(285, "2")]),
            "tiff 32-bit float" => TiffPages(false, 3, 2, 32, [Text(285, "1")]),
            "tiff Photoshop layers" => Tiff(true, 3, 2, Blob(37724, TiffPhotoshopLayers())),
            "tiff Photoshop layers, 16 bits" => Tiff(false, 3, 2, Blob(37724, TiffPhotoshopLayers("Lr16"))),
            "tiff Photoshop layers, little-endian" => Tiff(false, 3, 2, Blob(37724, [.. "Adobe Photoshop Document Data Block\0MIB8ryaL"u8, 4, 0, 0, 0, 2, 0, 0, 0])),
            "tiff Photoshop block without layers" => Tiff(false, 3, 2, Blob(37724, [.. "Adobe Photoshop Document Data Block\0"u8, .. "8BIMLMsk"u8, 0, 0, 0, 2, 1, 2, 0, 0])),
            "tiff transparency and selection" => Tiff(true, 5, 2, Shorts(338, true, 2, 0)),
            "tiff gray and selection" => Tiff(false, 2, 1, Shorts(338, false, 0)),
            "tiff reduced page" => TiffPages(false, 3, 2, 8, [Text(285, "1")], [new(254, 4, 1, T32(false, 1))]),
            "tiff mask page" => TiffPages(true, 3, 2, 8, [Text(285, "1")], [new(254, 4, 1, T32(true, 4))]),
            "tiff sub-pictures" => Tiff(false, 3, 2, new TiffTag(330, 4, 2, [.. T32(false, 8), .. T32(false, 8)])),
            "tiff ImageJ stack" => Tiff(false, 3, 2, Text(270, "ImageJ=1.53\nimages=40\nslices=40\n")),
            "tiff map" => Tiff(false, 3, 2, Shorts(34735, false, 1, 1, 0, 0)),
            "tiff CMYK" => Tiff(false, 4, 5),
            "jpeg" => await EncodeAsync(Id),
            "jpeg progressive" => Magick(MagickFormat.Pjpeg, ColorSpace.sRGB),
            "jpeg with preview" => MultiPicture(await EncodeAsync(Id), await EncodeAsync(Id), 0x010002),
            "jpeg with camera data at the end" => [.. await EncodeAsync(Id), .. "SEFH"u8, 1, 2, 3, 4, .. "SEFT"u8],
            "jpeg Ultra HDR" => UltraHdr(),
            "jpeg second view" => MultiPicture(await EncodeAsync(Id), await EncodeAsync(Id), 0x020002),
            "jpeg motion photo" => [.. await EncodeAsync(Id), .. Mp4()],
            "jpeg second view and motion photo" => [.. MultiPicture(await EncodeAsync(Id), await EncodeAsync(Id), 0), .. Mp4()],
            "jpeg Ultra HDR motion photo" => [.. UltraHdr(), .. Mp4()],
            "jpeg CMYK" => Magick(MagickFormat.Jpeg, ColorSpace.CMYK),
            "png" => await EncodeAsync(WellKnownFormatIds.Png),
            "png one-frame animation" => WithChunks(await EncodeAsync(WellKnownFormatIds.Png), [("acTL", [0, 0, 0, 1, 0, 0, 0, 0])]),
            "png animated" => AnimatedPng(await EncodeAsync(WellKnownFormatIds.Png)),
            "png Fireworks" => WithChunks(await EncodeAsync(WellKnownFormatIds.Png), [("mkBF", new byte[72])]),
            "exr half" => Exr(("R", 1), ("G", 1), ("B", 1), ("A", 1)),
            "exr float" => Exr(("R", 2), ("G", 2), ("B", 2)),
            "exr depth" => Exr(("R", 1), ("G", 1), ("B", 1), ("Z", 2)),
            "exr render passes" => Exr(("R", 1), ("G", 1), ("B", 1), ("diffuse.R", 1)),
            "dds" => Dds(),
            "dds mip levels" => Dds(mips: 5),
            "dds cube map" => Dds(cube: true),
            "dds array" => Dds(slices: 3),
            "gif animated" => await EncodeAsync(WellKnownFormatIds.Gif, frames: 3),
            "ico three sizes" => await EncodeAsync(WellKnownFormatIds.Ico, frames: 3),
            "webp" => await EncodeAsync(WellKnownFormatIds.WebP),
            "jp2" => await EncodeAsync(WellKnownFormatIds.Jpeg2000, alpha: 90),
            "bmp" => await EncodeAsync(WellKnownFormatIds.Bmp),
            "tga" => await EncodeAsync(WellKnownFormatIds.Tga),
            "hdr" => await EncodeAsync(WellKnownFormatIds.RadianceHdr),
            "jxr" => await EncodeAsync(WellKnownFormatIds.JpegXr),
            _ => throw new ArgumentOutOfRangeException(nameof(name), name, "Unknown file."),
        }, extension);
    }

    private static async Task<byte[]> EncodeAsync(string format, byte alpha = 255, int frames = 1)
    {
        var pictures = Enumerable.Range(0, frames).Select(i => ImageFrameBuffer.CreateFilled(Width + (format == WellKnownFormatIds.Ico ? 8 * i : 0), Height, (byte)(10 + (i * 50)), 120, 200, alpha)).ToArray();
        if (format == WellKnownFormatIds.Gif)
        {
            Array.ForEach(pictures, p => p.FrameDelay = TimeSpan.FromMilliseconds(100));
        }

        var file = new MemoryStream();
        await Fixtures.Registry.EncodeAsync(pictures, file, new ImageEncodeOptions(format), Ct);
        return file.ToArray();
    }

    private static byte[] UltraHdr() => UltraHdrFixture.Assemble(
        UltraHdrFixture.Jpeg(UltraHdrFixture.BaseFrame()),
        UltraHdrFixture.Jpeg(UltraHdrFixture.MapFrame(16, 16, (0, 0, 0), (255, 255, 255)), grayscale: true),
        UltraHdrFixture.PrimaryXmp(),
        UltraHdrFixture.ScalarXmp(),
        secondaryIso: null);

    private static byte[] Magick(MagickFormat format, ColorSpace space)
    {
        using var image = new MagickImage(MagickColors.SteelBlue, Width, Height);
        image.ColorSpace = space;
        return image.ToByteArray(format);
    }
}
