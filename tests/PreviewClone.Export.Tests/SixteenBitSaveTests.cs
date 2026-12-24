using System.Buffers.Binary;
using ImageMagick;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Export;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Imaging.Codecs;
using PreviewClone.Imaging.Commands;
using PreviewClone.Imaging.Engine;
using PreviewClone.Imaging.Transforms;
using PreviewClone.Overlay;

namespace PreviewClone.Export.Tests;

/// <summary>
/// 16-bit PNG and TIFF files keep their 65536 levels from open through every edit to the saved or exported file. Sources are
/// written and results read with Magick.NET at full depth, so the App's own codecs are never compared with themselves.
/// </summary>
public sealed class SixteenBitSaveTests : IDisposable
{
    private const int Side = 64;

    private readonly string _folder = TestDocs.NewFolder();
    private readonly ImageCodecRegistry _codecs = new();
    private readonly ImageTransformService _transforms = new();

    /// <summary>The layouts a 16-bit file can have.</summary>
    public enum Layout
    {
        /// <summary>Opaque colour.</summary>
        Rgb,

        /// <summary>Colour with a partly transparent alpha channel.</summary>
        Rgba,

        /// <summary>One gray channel.</summary>
        Gray,
    }

    public static TheoryData<string, Layout> Files => new()
    {
        { "a.png", Layout.Rgb }, { "a.png", Layout.Rgba }, { "a.png", Layout.Gray },
        { "a.tif", Layout.Rgb }, { "a.tif", Layout.Rgba }, { "a.tif", Layout.Gray },
    };

    public void Dispose()
    {
        _codecs.Dispose();
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Theory]
    [MemberData(nameof(Files))]
    public async Task Open_IsNotHdr_AndAnUneditedSaveIsExact(string name, Layout layout)
    {
        var source = Pattern(layout);
        await using var document = await OpenAsync(Write(name, source));
        var image = document.GetPayload<ImageDocState>();

        Assert.False(image.IsHdrContent);
        Assert.Equal(1.0, image.PeakHeadroom);
        Assert.False(document.Capabilities.HasFlag(DocumentCapabilities.Hdr));
        Assert.Equal(16, image.Frames[0].Format.BitsPerChannel());
        Assert.Equal(layout == Layout.Rgba, image.SourceHasAlpha);
        Assert.Equal(ExportHdrSupport.NotApplicable, new ExportService(_codecs).GetHdrSupport(document, WellKnownFormatIds.Tiff, 16));

        await TestDocs.MakeDirtyAsync(document);
        await SaveAsync(document);

        AssertExact(source, Read(document.FilePath!));
        AssertDepth(document.FilePath!, 16, layout);
    }

    [Theory]
    [MemberData(nameof(Files))]
    public async Task RotateFlipCrop_AreExact(string name, Layout layout)
    {
        var source = Pattern(layout);
        await using var document = await OpenAsync(Write(name, source));
        var edits = new ImageEditService(_transforms, new AlphaGuardrail());
        await document.UndoStack.ExecuteAsync(edits.CreateRotate(document, 1));
        await document.UndoStack.ExecuteAsync(edits.CreateFlip(document, FlipAxis.Horizontal));
        await document.UndoStack.ExecuteAsync(edits.CreateCrop(document, new PixelRect(3, 5, 50, 40)).Command!);

        await SaveAsync(document);

        // Rotating clockwise and mirroring left-right swaps x and y.
        AssertExact(Samples.Create(50, 40, (x, y) => source[y + 5, x + 3]), Read(document.FilePath!));
    }

    [Theory]
    [MemberData(nameof(Files))]
    public async Task Undo_RestoresTheExactPixels(string name, Layout layout)
    {
        var source = Pattern(layout);
        await using var document = await OpenAsync(Write(name, source));
        var state = document.GetPayload<ImageDocState>();
        await document.UndoStack.ExecuteAsync(new ResizeImageCommand(state, 20, 20, 96, 96, ResampleFilter.Lanczos, _transforms));
        await document.UndoStack.ExecuteAsync(new RotateImageCommand(state, 1, _transforms));
        await document.UndoStack.UndoAsync();
        await document.UndoStack.UndoAsync();
        await TestDocs.MakeDirtyAsync(document);

        await SaveAsync(document);

        AssertExact(source, Read(document.FilePath!));
    }

    [Theory]
    [MemberData(nameof(Files))]
    public async Task Resize_KeepsTheLevels(string name, Layout layout)
    {
        // A diagonal ramp: a resampled pixel must land between its neighbours, closer than an 8-bit step.
        var source = Samples.Create(Side, Side, (x, y) =>
        {
            var v = (ushort)(((x * Side) + (y * 13)) * 13);
            return layout switch
            {
                Layout.Gray => [v, v, v, 65535],
                Layout.Rgb => [v, (ushort)(65535 - v), (ushort)(v / 2), 65535],
                _ => [v, (ushort)(65535 - v), (ushort)(v / 2), (ushort)(30000 + (y * 500))],
            };
        });
        await using var document = await OpenAsync(Write(name, source));
        await document.UndoStack.ExecuteAsync(new ResizeImageCommand(document.GetPayload<ImageDocState>(), Side * 2, Side * 2, 96, 96, ResampleFilter.Bilinear, _transforms));

        await SaveAsync(document);

        var saved = Read(document.FilePath!);
        Assert.Equal((Side * 2, Side * 2), (saved.Width, saved.Height));
        Assert.True(Levels(saved) > 4000, $"{Levels(saved)} levels");
        for (var y = 4; y < (Side * 2) - 4; y++)
        {
            for (var x = 4; x < (Side * 2) - 4; x++)
            {
                // Bilinear interpolation of a plane is the plane itself.
                double sx = ((x + 0.5) / 2) - 0.5, sy = ((y + 0.5) / 2) - 0.5;
                Assert.InRange(saved[x, y][0] - (((sx * Side) + (sy * 13)) * 13), -40, 40);
            }
        }
    }

    [Theory]
    [MemberData(nameof(Files))]
    public async Task ColourAdjustments_KeepTheLevels(string name, Layout layout)
    {
        var source = Pattern(layout);
        await using var document = await OpenAsync(Write(name, source));
        document.GetPayload<ImageDocState>().Adjustments = GpuAdjustmentStack.Identity with { Exposure = -0.25f, Contrast = 0.1f };
        await TestDocs.MakeDirtyAsync(document);

        await SaveAsync(document);

        var saved = Read(document.FilePath!);
        Assert.True(Levels(saved) > 3000, $"{Levels(saved)} levels");
        var stack = GpuAdjustmentStack.Identity with { Exposure = -0.25f, Contrast = 0.1f };
        for (var y = 0; y < Side; y++)
        {
            for (var x = 0; x < Side; x++)
            {
                var p = source[x, y];
                var c = AdjustmentMath.ApplyPointOperations(new LinearRgb(ColorSpaces.SrgbToLinear(p[0] / 65535.0), ColorSpaces.SrgbToLinear(p[1] / 65535.0), ColorSpaces.SrgbToLinear(p[2] / 65535.0)), stack);
                Assert.InRange(saved[x, y][0] - (Math.Clamp(ColorSpaces.LinearToSrgb(c.R), 0, 1) * 65535.0), -2, 2);
                Assert.InRange(saved[x, y][2] - (Math.Clamp(ColorSpaces.LinearToSrgb(c.B), 0, 1) * 65535.0), -2, 2);
                Assert.Equal(p[3], saved[x, y][3]);
            }
        }
    }

    [Theory]
    [MemberData(nameof(Files))]
    public async Task Markup_LeavesEveryOtherPixelExact(string name, Layout layout)
    {
        var source = Pattern(layout);
        await using var document = await OpenAsync(Write(name, source));
        await TestDocs.MakeDirtyAsync(document);

        await SaveAsync(document, new SolidRectRasterizer(8, 8, 16, 10, new ColorRgba(255, 0, 0, 255)));

        var expected = Samples.Create(Side, Side, (x, y) => x is >= 8 and < 24 && y is >= 8 and < 18 ? [65535, 0, 0, 65535] : source[x, y]);
        AssertExact(expected, Read(document.FilePath!));
    }

    [Theory]
    [MemberData(nameof(Files))]
    public async Task EraseSelectionAndRemoveBackground_KeepTheOtherPixelsExact(string name, Layout layout)
    {
        var source = Pattern(layout);
        await using var document = await OpenAsync(Write(name, source));
        var edits = new ImageEditService(_transforms, new AlphaGuardrail());
        await document.UndoStack.ExecuteAsync(edits.CreateEraseSelection(document, new RectSelection(new RectD(0, 0, 10, Side))).Command!);
        var mask = new byte[Side * Side];
        for (var i = 0; i < mask.Length; i++)
        {
            mask[i] = (byte)(i % Side >= 40 ? 0 : 255);
        }

        await document.UndoStack.ExecuteAsync(edits.CreateRemoveBackground(document, new AlphaMask(Side, Side, mask, VisionTier.CpuFallback)).Command!);
        await SaveAsync(document);

        var saved = Read(document.FilePath!);
        for (var y = 0; y < Side; y++)
        {
            for (var x = 0; x < Side; x++)
            {
                if (x is < 10 or >= 40)
                {
                    Assert.Equal(0, saved[x, y][3]);
                }
                else if (x < 36)
                {
                    Assert.Equal(source[x, y], saved[x, y]);
                }
            }
        }
    }

    [Theory]
    [InlineData("a.png", Layout.Rgb)]
    [InlineData("a.tif", Layout.Rgba)]
    [InlineData("a.tif", Layout.Gray)]
    public async Task ColourProfile_IsKept(string name, Layout layout)
    {
        var icc = layout == Layout.Gray ? GrayProfile() : ColorProfiles.AdobeRGB1998.ToByteArray();
        await using var document = await OpenAsync(Write(name, Pattern(layout), icc));
        await document.UndoStack.ExecuteAsync(new RotateImageCommand(document.GetPayload<ImageDocState>(), 1, _transforms));

        await SaveAsync(document);

        using var saved = new MagickImage(document.FilePath!);
        Assert.Equal(icc, saved.GetProfile("icc")?.ToByteArray());
        AssertDepth(document.FilePath!, 16, layout);
    }

    [Fact]
    public async Task GrayProfile_IsNotAttachedToColouredPixels()
    {
        await using var document = await OpenAsync(Write("a.tif", Pattern(Layout.Gray), GrayProfile()));
        await TestDocs.MakeDirtyAsync(document);

        await SaveAsync(document, new SolidRectRasterizer(8, 8, 16, 10, new ColorRgba(255, 0, 0, 255)));

        using var saved = new MagickImage(document.FilePath!);
        Assert.Null(saved.GetProfile("icc"));
        AssertDepth(document.FilePath!, 16, Layout.Rgb);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MultiPageTiff_WithMixedDepths_KeepsEachPageAtItsOwnDepth(bool rotate)
    {
        var deep = Pattern(Layout.Rgb);
        var gray = Pattern(Layout.Gray);
        using (var pages = new MagickImageCollection())
        {
            pages.Add(ToMagick(deep, Layout.Rgb));
            pages.Add(new MagickImage(MagickColors.SteelBlue, 40, 30) { Depth = 8 });
            pages.Add(ToMagick(gray, Layout.Gray));
            pages.Write(Path.Combine(_folder, "scan.tif"), MagickFormat.Tiff);
        }

        await using var document = await OpenAsync(Path.Combine(_folder, "scan.tif"));
        var state = document.GetPayload<ImageDocState>();
        Assert.Equal([16, 8, 16], state.Frames.Select(f => f.Format.BitsPerChannel()));
        if (rotate)
        {
            // Four quarter turns: every page goes through the rotation and ends up where it was.
            await document.UndoStack.ExecuteAsync(new RotateImageCommand(state, 3, _transforms));
            await document.UndoStack.ExecuteAsync(new RotateImageCommand(state, 1, _transforms));
        }
        else
        {
            await TestDocs.MakeDirtyAsync(document);
        }

        await SaveAsync(document);

        using var saved = new MagickImageCollection(document.FilePath!);
        Assert.Equal([16u, 8u, 16u], saved.Select(p => p.Depth));
        AssertExact(deep, Read(saved[0]));
        AssertExact(gray, Read(saved[2]));
        Assert.Equal((40u, 30u), (saved[1].Width, saved[1].Height));
        Assert.Equal((70, 130, 180), ((int)saved[1].GetPixels().GetPixel(5, 5).ToColor()!.R >> 8, (int)saved[1].GetPixels().GetPixel(5, 5).ToColor()!.G >> 8, (int)saved[1].GetPixels().GetPixel(5, 5).ToColor()!.B >> 8));
    }

    [Theory]
    [InlineData(WellKnownFormatIds.Tiff, ".tif")]
    [InlineData(WellKnownFormatIds.Png, ".png")]
    [InlineData(WellKnownFormatIds.Jpeg2000, ".jp2")]
    [InlineData(WellKnownFormatIds.Psd, ".psd")]
    [InlineData(WellKnownFormatIds.JpegXr, ".jxr")]
    public async Task Export_AtSixteenBits_KeepsTheLevels(string formatId, string extension)
    {
        if (_codecs.FindById(formatId) is not { CanEncode: true })
        {
            Assert.Skip($"No {formatId} encoder on this machine.");
        }

        var source = Pattern(Layout.Rgb);
        await using var document = await OpenAsync(Write("a.png", source));
        var target = Path.Combine(_folder, "out" + extension);

        var result = await new ExportService(_codecs).ExportAsync(new ExportJobSpec(document, formatId, target, Quality: 1.0, BitDepth: 16), null, default);

        Assert.True(result.Succeeded, result.Message);
        await using var reopened = await OpenAsync(target);
        Assert.Equal(16, reopened.GetPayload<ImageDocState>().Frames[0].Format.BitsPerChannel());
        var roundTrip = Path.Combine(_folder, "check.png");
        Assert.True((await new ExportService(_codecs).ExportAsync(new ExportJobSpec(reopened, WellKnownFormatIds.Png, roundTrip, BitDepth: 16), null, default)).Succeeded);
        var saved = Read(roundTrip);
        if (formatId == WellKnownFormatIds.JpegXr)
        {
            Assert.True(Levels(saved) > 3000, $"{Levels(saved)} levels");
        }
        else
        {
            AssertExact(source, saved);
        }
    }

    [Theory]
    [InlineData(WellKnownFormatIds.Png, ".png")]
    [InlineData(WellKnownFormatIds.Tiff, ".tif")]
    public async Task Export_AtEightBits_RoundsToNearest(string formatId, string extension)
    {
        var source = Pattern(Layout.Rgb);
        await using var document = await OpenAsync(Write("a.tif", source));
        var target = Path.Combine(_folder, "out" + extension);

        Assert.True((await new ExportService(_codecs).ExportAsync(new ExportJobSpec(document, formatId, target, BitDepth: 8), null, default)).Succeeded);

        AssertDepth(target, 8, Layout.Rgba); // the export asked for the alpha channel (the default)
        var expected = Samples.Create(Side, Side, (x, y) => source[x, y].Select(v => (ushort)((int)Math.Round(v * 255 / 65535.0, MidpointRounding.AwayFromZero) * 257)).ToArray());
        AssertExact(expected, Read(target));
    }

    [Fact]
    public async Task SaveAs_PngToTiff_KeepsTheLevels()
    {
        var source = Pattern(Layout.Rgba);
        await using var document = await OpenAsync(Write("a.png", source));
        var target = Path.Combine(_folder, "b.tif");

        await new DocumentPersistenceService(_codecs).SaveAsAsync(document, target, default);

        AssertExact(source, Read(target));
    }

    [Fact]
    public async Task ExtractedFrame_KeepsSixteenBits()
    {
        var source = Pattern(Layout.Rgb);
        await using var document = await OpenAsync(Write("a.tif", source));
        await using var single = new ImageEngine(_codecs, new OverlaySceneGraphFactory()).CreateFrameDocument(document, 0);
        var target = Path.Combine(_folder, "frame.png");

        await new DocumentPersistenceService(_codecs).SaveAsAsync(single, target, default);

        AssertExact(source, Read(target));
    }

    /// <summary>4096 pixels, every one with a value of its own in every channel.</summary>
    private static Samples Pattern(Layout layout) => Samples.Create(Side, Side, (x, y) =>
    {
        var i = (y * Side) + x;
        var v = (ushort)((i * 16) + 7);
        return layout switch
        {
            Layout.Gray => [v, v, v, 65535],
            Layout.Rgb => [v, (ushort)(65535 - v), (ushort)((i * 2371) & 0xFFFF), 65535],
            _ => [v, (ushort)(65535 - v), (ushort)((i * 2371) & 0xFFFF), (ushort)(20000 + (i * 11))],
        };
    });

    [Theory]
    [InlineData("copy.jpg", true)]
    [InlineData("copy.tif", false)]
    public async Task SaveAs_SaysWhenTheFormatHoldsOnlyEightBits(string name, bool isNarrowed)
    {
        await using var document = await OpenAsync(Write("a.png", Pattern(Layout.Rgb)));

        var result = await new DocumentPersistenceService(_codecs).SaveDocumentAsAsync(document, Path.Combine(_folder, name), TestContext.Current.CancellationToken);

        Assert.True(result.Written);
        Assert.Equal(isNarrowed, result.Note is not null);
        if (isNarrowed)
        {
            Assert.Contains("16 bits per channel", result.Note, StringComparison.Ordinal);
        }

        // The next Save writes the file the user already knows about.
        await TestDocs.MakeDirtyAsync(document);
        Assert.Null((await new DocumentPersistenceService(_codecs).SaveDocumentAsync(document, TestContext.Current.CancellationToken)).Note);
    }

    [Fact]
    public async Task SaveAs_OfAnEightBitImage_HasNoNote()
    {
        var path = Path.Combine(_folder, "plain.png");
        await using (var stream = File.Create(path))
        {
            await _codecs.EncodeAsync([ImageFrameBuffer.CreateFilled(8, 8, 1, 2, 3, 255)], stream, new ImageEncodeOptions(WellKnownFormatIds.Png), TestContext.Current.CancellationToken);
        }

        await using var document = await OpenAsync(path);

        Assert.Null((await new DocumentPersistenceService(_codecs).SaveDocumentAsAsync(document, Path.Combine(_folder, "plain.jpg"), TestContext.Current.CancellationToken)).Note);
    }

    private static int Levels(Samples samples) => Enumerable.Range(0, samples.Width * samples.Height).Select(i => samples[i % samples.Width, i / samples.Width][0]).Distinct().Count();

    private static void AssertExact(Samples expected, Samples actual)
    {
        Assert.Equal((expected.Width, expected.Height), (actual.Width, actual.Height));
        for (var y = 0; y < expected.Height; y++)
        {
            for (var x = 0; x < expected.Width; x++)
            {
                if (!expected[x, y].AsSpan().SequenceEqual(actual[x, y]))
                {
                    Assert.Fail($"Pixel ({x}, {y}): expected [{string.Join(", ", expected[x, y])}], got [{string.Join(", ", actual[x, y])}]; {Levels(actual)} levels in the file.");
                }
            }
        }
    }

    /// <summary>Reads depth and channel count from the PNG header or the TIFF directory itself.</summary>
    private static void AssertDepth(string path, int bits, Layout layout)
    {
        var channels = layout switch { Layout.Gray => 1, Layout.Rgb => 3, _ => 4 };
        var bytes = File.ReadAllBytes(path);
        if (Path.GetExtension(path) == ".png")
        {
            Assert.Equal((bits, layout switch { Layout.Gray => 0, Layout.Rgb => 2, _ => 6 }), (bytes[24], bytes[25]));
            return;
        }

        Assert.Equal((byte)'I', bytes[0]);
        var directory = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4));
        int depth = 0, samples = 1;
        for (var i = 0; i < BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(directory)); i++)
        {
            var entry = bytes.AsSpan(directory + 2 + (i * 12), 12);
            var tag = BinaryPrimitives.ReadUInt16LittleEndian(entry);
            if (tag == 258)
            {
                var count = BinaryPrimitives.ReadUInt32LittleEndian(entry[4..]);
                depth = count <= 2 ? BinaryPrimitives.ReadUInt16LittleEndian(entry[8..]) : BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan((int)BinaryPrimitives.ReadUInt32LittleEndian(entry[8..])));
            }
            else if (tag == 277)
            {
                samples = BinaryPrimitives.ReadUInt16LittleEndian(entry[8..]);
            }
        }

        Assert.Equal(bits, depth);
        Assert.Equal(channels, samples);
    }

    private static Samples Read(string path)
    {
        using var image = new MagickImage(path);
        return Read(image);
    }

    private static Samples Read(IMagickImage<float> image)
    {
        using var pixels = image.GetPixels();
        var values = pixels.ToShortArray(PixelMapping.RGBA)!;
        var width = (int)image.Width;
        return Samples.Create(width, (int)image.Height, (x, y) => values.AsSpan(((y * width) + x) * 4, 4).ToArray());
    }

    private static MagickImage ToMagick(Samples samples, Layout layout)
    {
        var values = new ushort[samples.Width * samples.Height * 4];
        for (var i = 0; i < samples.Width * samples.Height; i++)
        {
            samples[i % samples.Width, i / samples.Width].CopyTo(values, i * 4);
        }

        var image = new MagickImage(MagickColors.Transparent, (uint)samples.Width, (uint)samples.Height);
        image.ImportPixels(System.Runtime.InteropServices.MemoryMarshal.AsBytes<ushort>(values).ToArray(), new PixelImportSettings((uint)samples.Width, (uint)samples.Height, StorageType.Short, PixelMapping.RGBA));
        if (layout != Layout.Rgba)
        {
            image.Alpha(AlphaAction.Off);
        }

        image.ColorType = layout switch { Layout.Gray => ColorType.Grayscale, Layout.Rgb => ColorType.TrueColor, _ => ColorType.TrueColorAlpha };
        image.Depth = 16;
        return image;
    }

    private string Write(string name, Samples samples, byte[]? icc = null)
    {
        var path = Path.Combine(_folder, name);
        var isGray = Enumerable.Range(0, samples.Width).All(x => samples[x, 0][0] == samples[x, 0][1]);
        var layout = isGray ? Layout.Gray : samples[0, 0][3] == 65535 ? Layout.Rgb : Layout.Rgba;
        using var image = ToMagick(samples, layout);
        if (icc is not null)
        {
            image.SetProfile(new ImageProfile("icc", icc));
        }

        image.Write(path);
        AssertDepth(path, 16, layout);
        AssertExact(samples, Read(path));
        return path;
    }

    private Task<PreviewDocument> OpenAsync(string path)
        => new ImageEngine(_codecs, new OverlaySceneGraphFactory()).OpenAsync(new FileDocumentSource(path), DocumentOpenOptions.Default, default);

    private Task SaveAsync(PreviewDocument document, SolidRectRasterizer? rasterizer = null)
        => new DocumentPersistenceService(_codecs, rasterizer: rasterizer).SaveAsync(document, default);

    /// <summary>A minimal ICC v2 gray profile with gamma 1.8.</summary>
    private static byte[] GrayProfile()
    {
        static byte[] Tag(string type, params byte[] body)
        {
            var data = new byte[(8 + body.Length + 3) & ~3];
            System.Text.Encoding.ASCII.GetBytes(type).CopyTo(data, 0);
            body.CopyTo(data, 8);
            return data;
        }

        var name = System.Text.Encoding.ASCII.GetBytes("Test Gray\0");
        var description = new byte[4 + name.Length + 78];
        BinaryPrimitives.WriteInt32BigEndian(description, name.Length);
        name.CopyTo(description, 4);
        var tags = new (string Signature, byte[] Data)[]
        {
            ("desc", Tag("desc", description)),
            ("cprt", Tag("text", System.Text.Encoding.ASCII.GetBytes("None\0"))),
            ("wtpt", Tag("XYZ ", 0x00, 0x00, 0xF6, 0xD6, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0xD3, 0x2D)),
            ("kTRC", Tag("curv", 0x00, 0x00, 0x00, 0x01, 0x01, 0xCD, 0x00, 0x00)),
        };
        var offset = 128 + 4 + (tags.Length * 12);
        var profile = new byte[offset + tags.Sum(t => t.Data.Length)];
        BinaryPrimitives.WriteInt32BigEndian(profile, profile.Length);
        BinaryPrimitives.WriteInt32BigEndian(profile.AsSpan(8), 0x02200000);
        System.Text.Encoding.ASCII.GetBytes("mntrGRAYXYZ ").CopyTo(profile, 12);
        new byte[] { 0x07, 0xEA, 0, 1, 0, 1, 0, 0, 0, 0, 0, 0 }.CopyTo(profile, 24);
        System.Text.Encoding.ASCII.GetBytes("acsp").CopyTo(profile, 36);
        new byte[] { 0x00, 0x00, 0xF6, 0xD6, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0xD3, 0x2D }.CopyTo(profile, 68);
        BinaryPrimitives.WriteInt32BigEndian(profile.AsSpan(128), tags.Length);
        for (var i = 0; i < tags.Length; i++)
        {
            var entry = profile.AsSpan(132 + (i * 12));
            System.Text.Encoding.ASCII.GetBytes(tags[i].Signature).CopyTo(entry);
            BinaryPrimitives.WriteInt32BigEndian(entry[4..], offset);
            BinaryPrimitives.WriteInt32BigEndian(entry[8..], tags[i].Data.Length);
            tags[i].Data.CopyTo(profile, offset);
            offset += tags[i].Data.Length;
        }

        return profile;
    }

    /// <summary>16-bit R, G, B, A samples of a picture.</summary>
    private sealed class Samples
    {
        private readonly ushort[][] _pixels;

        private Samples(int width, int height, ushort[][] pixels) => (Width, Height, _pixels) = (width, height, pixels);

        public int Width { get; }

        public int Height { get; }

        public ushort[] this[int x, int y] => _pixels[(y * Width) + x];

        public static Samples Create(int width, int height, Func<int, int, ushort[]> pixel)
        {
            var pixels = new ushort[width * height][];
            for (var i = 0; i < pixels.Length; i++)
            {
                pixels[i] = pixel(i % width, i / width);
            }

            return new Samples(width, height, pixels);
        }
    }
}
