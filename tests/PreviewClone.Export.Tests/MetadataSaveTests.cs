using System.Buffers.Binary;
using System.Text;
using MetadataExtractor;
using MetadataExtractor.Formats.Exif;
using MetadataExtractor.Formats.Iptc;
using MetadataExtractor.Formats.Xmp;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Documents;
using PreviewClone.Imaging.Codecs;
using PreviewClone.Imaging.Commands;
using PreviewClone.Imaging.Engine;
using PreviewClone.Imaging.Transforms;
using PreviewClone.Overlay;
using static PreviewClone.Imaging.Tests.TestSupport.ContainerFiles;
using Directory = System.IO.Directory;

namespace PreviewClone.Export.Tests;

/// <summary>
/// An edited picture that is saved in its own file keeps the camera data, the descriptions and the comments, in every format that
/// has a place for them. The saved files are read by MetadataExtractor, not by code of the App.
/// </summary>
public sealed class MetadataSaveTests : IDisposable
{
    private const string Xmp = "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:xmp=\"http://ns.adobe.com/xap/1.0/\" xmp:Rating=\"4\"/></rdf:RDF></x:xmpmeta>";
    private static readonly byte[] Iptc = [0x1C, 2, 80, 0, 4, .. "Jane"u8, 0x1C, 2, 25, 0, 3, .. "cat"u8, 0];
    private readonly string _folder = TestDocs.NewFolder();
    private readonly ImageCodecRegistry _codecs = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _codecs.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(true, 3)]
    public async Task Tiff_KeepsDescriptionCameraDataAndPlace(bool bigEndian, int pages)
    {
        var saved = await SaveTurnedAsync("scan.tif", TiffWithMetadata(bigEndian, pages));

        var directories = ImageMetadataReader.ReadMetadata(new MemoryStream(saved));
        var main = directories.OfType<ExifIfd0Directory>().ToArray();
        Assert.Equal("A cat", main[0].GetString(ExifDirectoryBase.TagImageDescription));
        Assert.Equal("Jane", main[0].GetString(ExifDirectoryBase.TagArtist));
        Assert.Equal("(c) Jane", main[0].GetString(ExifDirectoryBase.TagCopyright));
        Assert.False(main[0].ContainsTag(ExifDirectoryBase.TagOrientation) && main[0].GetInt32(ExifDirectoryBase.TagOrientation) != 1);
        var camera = Assert.Single(directories.OfType<ExifSubIfdDirectory>(), d => d.ContainsTag(ExifDirectoryBase.TagIsoEquivalent));
        Assert.Equal(400, camera.GetInt32(ExifDirectoryBase.TagIsoEquivalent));
        Assert.Equal(new Rational(1, 250), camera.GetRational(ExifDirectoryBase.TagExposureTime));
        var place = Assert.Single(directories.OfType<GpsDirectory>());
        Assert.Equal(52.5, place.GetGeoLocation()!.Value.Latitude, 4);
        Assert.Equal("Jane", Assert.Single(directories.OfType<IptcDirectory>()).GetString(IptcDirectory.TagByLine));
        Assert.Contains(directories.OfType<XmpDirectory>(), d => d.XmpMeta!.GetPropertyString("http://ns.adobe.com/xap/1.0/", "xmp:Rating") == "4");
        Assert.True(saved.AsSpan().IndexOf("private data"u8) < 0); // A program's own tags may point into the old file.

        var decoded = await _codecs.DecodeAsync(new MemoryStream(saved), ".tif", Ct);
        Assert.Equal(pages, decoded.Frames.Count);
        Assert.All(decoded.Frames, f => Assert.Equal((Height, Width), (f.Width, f.Height)));
        for (var page = 1; page <= pages; page++)
        {
            Assert.Equal(1, Count(saved, $"Page name {page}"));
        }
    }

    /// <summary>Saving again and again must not let the file grow by another copy each time.</summary>
    [Fact]
    public async Task Tiff_SavedAgain_DoesNotGrow()
    {
        var first = await SaveTurnedAsync("scan.tif", TiffWithMetadata(false, 1));
        var second = await SaveTurnedAsync("scan.tif", first);
        var third = await SaveTurnedAsync("scan.tif", await SaveTurnedAsync("scan.tif", second));
        Assert.InRange(third.Length, 1, first.Length + 16);
        Assert.Equal(1, Count(third, "(c) Jane"));
    }

    /// <summary>What describes the arrangement of the old file must not travel: it would be wrong, and make the copy a protected file again.</summary>
    [Fact]
    public async Task ImageJStack_SavedAsACopy_IsAnOrdinaryFile()
    {
        var path = Path.Combine(_folder, "stack.tif");
        await File.WriteAllBytesAsync(path, Tiff(false, 3, 2, Text(270, "ImageJ=1.53\nimages=40\nslices=40\n"), Text(315, "Jane")), Ct);
        await using var document = await OpenAsync(path);
        await RotateAsync(document);
        var copy = Path.Combine(_folder, "copy.tif");
        await new DocumentPersistenceService(_codecs).SaveDocumentAsAsync(document, copy, Ct);
        await using var again = await OpenAsync(copy);
        Assert.Equal(FileOnlyContent.None, again.GetPayload<ImageDocState>().FileOnlyContent);
        Assert.Equal(1, Count(await File.ReadAllBytesAsync(copy, Ct), "Jane"));
    }

    [Fact]
    public async Task Psd_KeepsDescriptions_AndDropsTheOldThumbnailAndGuides()
    {
        var source = Psd(resources:
        [
            (1028, Iptc), (1032, "guides"u8.ToArray()), (1034, [1]), (1035, "https://example.org/"u8.ToArray()),
            (1036, "old thumbnail"u8.ToArray()), (1058, Exif(orientation: 1)), (1060, Encoding.UTF8.GetBytes(Xmp)),
        ]);

        var saved = await SaveTurnedAsync("art.psd", source);

        var directories = ImageMetadataReader.ReadMetadata(new MemoryStream(saved));
        Assert.Equal("Jane", Assert.Single(directories.OfType<IptcDirectory>()).GetString(IptcDirectory.TagByLine));
        Assert.Equal("Jane", directories.OfType<ExifIfd0Directory>().Single(d => d.ContainsTag(ExifDirectoryBase.TagArtist)).GetString(ExifDirectoryBase.TagArtist));
        Assert.Contains(directories.OfType<XmpDirectory>(), d => d.XmpMeta!.GetPropertyString("http://ns.adobe.com/xap/1.0/", "xmp:Rating") == "4");
        Assert.Equal(1, Count(saved, "https://example.org/"));
        Assert.Equal(0, Count(saved, "old thumbnail"));
        Assert.Equal(0, Count(saved, "guides"));
        var decoded = await _codecs.DecodeAsync(new MemoryStream(saved), ".psd", Ct);
        Assert.Equal((Height, Width), (decoded.Frames[0].Width, decoded.Frames[0].Height));
        Assert.InRange((await SaveTurnedAsync("art.psd", saved)).Length, 1, saved.Length + 16);
    }

    [Theory]
    [InlineData(255)]
    [InlineData(90)]
    public async Task WebP_KeepsCameraDataAndXmp(byte alpha)
    {
        var picture = await EncodeAsync(WellKnownFormatIds.WebP, alpha);
        var body = new MemoryStream();
        if (!picture.AsSpan(12).StartsWith("VP8X"u8))
        {
            body.Write([.. "VP8X"u8, 10, 0, 0, 0, (byte)(0x0C | (alpha < 255 ? 0x10 : 0)), 0, 0, 0, Width - 1, 0, 0, Height - 1, 0, 0]);
            body.Write(picture.AsSpan(12));
        }
        else
        {
            body.Write(picture.AsSpan(12));
            body.GetBuffer()[8] |= 0x0C;
        }

        foreach (var (type, data) in new[] { ("EXIF", Exif(orientation: 1)), ("XMP ", Encoding.UTF8.GetBytes(Xmp)) })
        {
            body.Write(Encoding.ASCII.GetBytes(type));
            body.Write(BitConverter.GetBytes(data.Length));
            body.Write(data);
            body.Write(new byte[data.Length % 2]);
        }

        var saved = await SaveTurnedAsync("photo.webp", [.. "RIFF"u8, .. BitConverter.GetBytes((int)body.Length + 4), .. "WEBP"u8, .. body.ToArray()]);

        var directories = ImageMetadataReader.ReadMetadata(new MemoryStream(saved));
        Assert.Equal("Jane", directories.OfType<ExifIfd0Directory>().Single().GetString(ExifDirectoryBase.TagArtist));
        Assert.Equal("4", directories.OfType<XmpDirectory>().Single().XmpMeta!.GetPropertyString("http://ns.adobe.com/xap/1.0/", "xmp:Rating"));
        Assert.Equal(saved.Length - 8, BitConverter.ToInt32(saved, 4));
        Assert.True(saved.AsSpan(12).StartsWith("VP8X"u8));
        Assert.Equal(0x0C, saved[20] & 0x0C);
        var decoded = await _codecs.DecodeAsync(new MemoryStream(saved), ".webp", Ct);
        Assert.Equal((Height, Width, alpha < 255), (decoded.Frames[0].Width, decoded.Frames[0].Height, decoded.HasAlpha));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task Gif_KeepsCommentAndXmp(int frames)
    {
        var picture = await EncodeAsync(WellKnownFormatIds.Gif, frames: frames);
        byte[] magic = [1, .. Enumerable.Range(0, 256).Select(i => (byte)(255 - i)), 0];
        var source = (byte[])[.. picture[..^1], 0x21, 0xFE, 5, .. "Hello"u8, 0, 0x21, 0xFF, 11, .. "XMP DataXMP"u8, .. Encoding.UTF8.GetBytes(Xmp), .. magic, 0x3B];

        var saved = await SaveTurnedAsync("cat.gif", source);

        Assert.Equal(1, Count(saved, "Hello"));
        var directories = ImageMetadataReader.ReadMetadata(new MemoryStream(saved));
        Assert.Contains(directories.SelectMany(d => d.Tags), t => t.Description == "Hello");
        Assert.Equal("4", directories.OfType<XmpDirectory>().Single().XmpMeta!.GetPropertyString("http://ns.adobe.com/xap/1.0/", "xmp:Rating"));
        Assert.Equal(frames, (await _codecs.DecodeAsync(new MemoryStream(saved), ".gif", Ct)).Frames.Count);
        Assert.InRange((await SaveTurnedAsync("cat.gif", saved)).Length, 1, saved.Length + 16);
    }

    /// <summary>
    /// A comment stays; the small preview in the camera data shows the picture before the edit (also what was cropped away), and
    /// the note of a video belongs to the file that has it.
    /// </summary>
    [Fact]
    public async Task Jpeg_KeepsTheComment_AndDropsTheOldPreviewAndTheNoteOfAVideo()
    {
        var picture = await EncodeAsync(WellKnownFormatIds.Jpeg);
        var preview = await EncodeAsync(WellKnownFormatIds.Jpeg);
        var note = "http://ns.adobe.com/xap/1.0/\0" + Xmp.Replace("xmp:Rating", "xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" GCamera:MotionPhoto=\"1\" xmp:Rating", StringComparison.Ordinal);
        var source = WithSegments(picture, (0xE1, [.. "Exif\0\0"u8, .. Exif(orientation: 1, preview)]), (0xE1, Encoding.UTF8.GetBytes(note)), (0xFE, "Taken by Jane's cat"u8.ToArray()));
        Assert.Contains(ImageMetadataReader.ReadMetadata(new MemoryStream(source)), d => d is ExifThumbnailDirectory);

        var saved = await SaveTurnedAsync("photo.jpg", source);

        var directories = ImageMetadataReader.ReadMetadata(new MemoryStream(saved));
        Assert.Equal(1, Count(saved, "Taken by Jane's cat"));
        Assert.Equal("Jane", directories.OfType<ExifIfd0Directory>().Single().GetString(ExifDirectoryBase.TagArtist));
        Assert.DoesNotContain(directories, d => d is ExifThumbnailDirectory);
        Assert.True(saved.AsSpan().IndexOf(preview.AsSpan(preview.Length - 40)) is var at && at == saved.AsSpan().LastIndexOf(preview.AsSpan(preview.Length - 40)));
        Assert.Equal(1, Count(saved, "MotionPhoto=\"0\""));
        Assert.Contains(directories.OfType<XmpDirectory>(), d => d.XmpMeta!.GetPropertyString("http://ns.adobe.com/xap/1.0/", "xmp:Rating") == "4");
    }

    /// <summary>Chunks that a program calls safe to copy stay; those that depend on the old pixels or their arrangement do not.</summary>
    [Fact]
    public async Task Png_KeepsChunksThatAreSafeToCopy()
    {
        var picture = await EncodeAsync(WellKnownFormatIds.Png);
        var source = WithChunks(picture, [("prVt", "mine"u8.ToArray()), ("prVT", "of the pixels"u8.ToArray()), ("oFFs", new byte[9]), ("tEXt", "Author\0Jane"u8.ToArray()), ("tIME", [7, 230, 1, 1, 1, 1, 1])]);

        var saved = await SaveTurnedAsync("chart.png", source);

        var types = Chunks(saved).Select(c => c.Type).ToArray();
        Assert.Single(types, "prVt");
        Assert.Single(types, "tEXt");
        Assert.DoesNotContain("prVT", types);
        Assert.DoesNotContain("oFFs", types);
        Assert.DoesNotContain("tIME", types);
        Assert.Equal((Height, Width), await SizeAsync(saved, ".png"));
    }

    /// <summary>Damaged metadata must never be the reason that a picture cannot be saved, or that the saved one does not open.</summary>
    [Theory]
    [InlineData("a.tif")]
    [InlineData("a.psd")]
    [InlineData("a.gif")]
    [InlineData("a.webp")]
    [InlineData("a.png")]
    [InlineData("a.jpg")]
    public async Task DamagedSource_DoesNotStopTheSave(string name)
    {
        var id = _codecs.FindByExtension(Path.GetExtension(name))!.Id;
        var encoded = await EncodeAsync(id);
        var good = name switch
        {
            "a.tif" => TiffWithMetadata(true, 2),
            "a.psd" => Psd(resources: [(1028, Iptc), (1058, Exif(6)), (1060, Encoding.UTF8.GetBytes(Xmp))]),
            "a.jpg" => WithSegments(encoded, (0xE1, [.. "Exif\0\0"u8, .. Exif(6, encoded)]), (0xFE, "Hello"u8.ToArray())),
            "a.png" => WithChunks(encoded, [("eXIf", Exif(6, encoded)), ("prVt", [1, 2, 3])]),
            "a.gif" => [.. encoded[..^1], 0x21, 0xFE, 5, .. "Hello"u8, 0, 0x3B],
            _ => [.. encoded, .. "EXIF"u8, .. BitConverter.GetBytes(Exif(6).Length), .. Exif(6)],
        };
        var random = new Random(5);
        for (var i = 0; i < 120; i++)
        {
            var source = good[..(i % 3 == 0 ? random.Next(good.Length + 1) : good.Length)];
            for (var k = 0; k < i % 7 && source.Length > 0; k++)
            {
                source[random.Next(source.Length)] = random.Next(3) switch { 0 => 0xFF, 1 => 0, _ => (byte)random.Next(256) };
            }

            var from = Path.Combine(_folder, "source" + Path.GetExtension(name));
            var to = Path.Combine(_folder, "target" + Path.GetExtension(name));
            await File.WriteAllBytesAsync(from, source, Ct);
            await File.WriteAllBytesAsync(to, encoded, Ct);
            await IO.ImageMetadataCarrier.CarryFileAsync(id, from, to, includeXmp: true, Ct);
            Assert.Equal((Width, Height), await SizeAsync(await File.ReadAllBytesAsync(to, Ct), Path.GetExtension(name)));
        }
    }

    private async Task<(int Width, int Height)> SizeAsync(byte[] file, string extension)
    {
        var decoded = await _codecs.DecodeAsync(new MemoryStream(file), extension, Ct);
        return (decoded.Frames[0].Width, decoded.Frames[0].Height);
    }

    private async Task<byte[]> SaveTurnedAsync(string name, byte[] file)
    {
        var path = Path.Combine(_folder, name);
        await File.WriteAllBytesAsync(path, file, Ct);
        await using var document = await OpenAsync(path);
        await RotateAsync(document);
        Assert.True((await new DocumentPersistenceService(_codecs).SaveDocumentAsync(document, Ct)).Written);
        return await File.ReadAllBytesAsync(path, Ct);
    }

    private Task<PreviewDocument> OpenAsync(string path)
        => new ImageEngine(_codecs, new OverlaySceneGraphFactory()).OpenAsync(new FileDocumentSource(path), DocumentOpenOptions.Default, Ct);

    private static Task RotateAsync(PreviewDocument document)
        => document.UndoStack.ExecuteAsync(new RotateImageCommand(document.GetPayload<ImageDocState>(), 1, new ImageTransformService()), Ct);

    private async Task<byte[]> EncodeAsync(string format, byte alpha = 255, int frames = 1)
    {
        var pictures = Enumerable.Range(0, frames).Select(i => ImageFrameBuffer.CreateFilled(Width, Height, (byte)(10 + (i * 50)), 120, 200, alpha)).ToArray();
        if (frames > 1)
        {
            Array.ForEach(pictures, p => p.FrameDelay = TimeSpan.FromMilliseconds(100));
        }

        var file = new MemoryStream();
        await _codecs.EncodeAsync(pictures, file, new ImageEncodeOptions(format), Ct);
        return file.ToArray();
    }

    private static int Count(byte[] data, string text)
    {
        var (count, wanted) = (0, Encoding.ASCII.GetBytes(text));
        for (var rest = data.AsSpan(); rest.IndexOf(wanted) is >= 0 and var at; rest = rest[(at + 1)..])
        {
            count++;
        }

        return count;
    }

    /// <summary>EXIF data (little-endian TIFF structure) with an artist, the orientation and, when given, a preview in its second directory.</summary>
    private static byte[] Exif(ushort orientation, byte[]? preview = null)
    {
        using var file = new MemoryStream();
        file.Write("II*\0"u8);
        file.Write(new byte[4]);
        var next = WriteIfd(file, false, 4, [Shorts(274, false, orientation), Text(315, "Jane")]);
        if (preview is not null)
        {
            var at = (uint)file.Length;
            file.Write(preview);
            WriteIfd(file, false, next, [Shorts(259, false, 6), new(0x0201, 4, 1, T32(false, at)), new(0x0202, 4, 1, T32(false, (uint)preview.Length))]);
        }

        return file.ToArray();
    }

    /// <summary>A TIFF file with descriptions on every page, and the camera data and the place in directories of their own on the first one.</summary>
    private static byte[] TiffWithMetadata(bool bigEndian, int pages)
    {
        byte[] Fraction(params uint[] numbers) => numbers.SelectMany(n => T32(bigEndian, n)).ToArray();
        TiffTag[] Tags(int page, uint camera, uint place) =>
        [
            Text(270, "A cat"), Text(285, $"Page name {page}"), Text(315, "Jane"), Blob(700, Encoding.UTF8.GetBytes(Xmp)), Text(33432, "(c) Jane"),
            Blob(33723, Iptc), Text(65000, "private data"),
            .. page == 1 ? new TiffTag[] { new(34665, 4, 1, T32(bigEndian, camera)), new(34853, 4, 1, T32(bigEndian, place)) } : [],
        ];

        byte[] Build(uint camera, uint place) => TiffPages(bigEndian, 3, 2, 8, Enumerable.Range(1, pages).Select(p => Tags(p, camera, place)).ToArray());
        using var file = new MemoryStream();
        file.Write(Build(0, 0));
        var link = (int)file.Length;
        file.Write(new byte[4]);
        WriteIfd(file, bigEndian, link, [new(33434, 5, 1, Fraction(1, 250)), Shorts(34855, bigEndian, 400), new(37500, 7, 12, "maker's note"u8.ToArray())]);
        var cameraAt = ReadLink();
        link = (int)file.Length;
        file.Write(new byte[4]);
        WriteIfd(file, bigEndian, link, [Text(1, "N"), new(2, 5, 3, Fraction(52, 1, 30, 1, 0, 1)), Text(3, "E"), new(4, 5, 3, Fraction(13, 1, 15, 1, 0, 1))]);
        var placeAt = ReadLink();
        var result = file.ToArray();
        Build(cameraAt, placeAt).CopyTo(result, 0);
        return result;

        uint ReadLink() => bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(file.ToArray().AsSpan(link)) : BinaryPrimitives.ReadUInt32LittleEndian(file.ToArray().AsSpan(link));
    }
}
