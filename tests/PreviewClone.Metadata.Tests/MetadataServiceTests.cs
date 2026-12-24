using ImageMagick;
using PreviewClone.Core.Documents;
using PreviewClone.Metadata.Writing;

namespace PreviewClone.Metadata.Tests;

public sealed class MetadataServiceTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly MetadataService _service = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task ReadAsync_Jpeg_ReadsGeneralExifGpsIptcAndXmp()
    {
        var path = TestFixtures.CreateImage(_dir.File("photo.jpg"), MagickFormat.Jpeg, iptcKeywords: ["beach", "sunset"], xmpKeywords: ["sunset", "travel"], xmpDescription: "A red sky");

        var metadata = await _service.ReadAsync(path, Ct);

        Assert.Equal(64, metadata.PixelWidth);
        Assert.Equal(48, metadata.PixelHeight);
        Assert.Equal(new FileInfo(path).Length, metadata.FileSizeBytes);
        Assert.Contains(metadata.GetEntries(MetadataNamespace.General), e => e.DisplayName == "Dimensions" && e.Value == "64 × 48 pixels");
        Assert.Contains(metadata.GetEntries(MetadataNamespace.General), e => e.DisplayName == "Resolution" && e.Value == "300 dpi");
        Assert.Contains(metadata.GetEntries(MetadataNamespace.Tiff), e => e.DisplayName == "Make" && e.Value == "PreviewCloneCam");
        Assert.NotEmpty(metadata.GetEntries(MetadataNamespace.Gps));
        Assert.NotEmpty(metadata.GetEntries(MetadataNamespace.Iptc));
        Assert.NotEmpty(metadata.GetEntries(MetadataNamespace.Xmp));
        Assert.NotNull(metadata.Location);
        Assert.Equal(TestFixtures.Latitude, metadata.Location!.Value.Latitude, 3);
        Assert.Equal(TestFixtures.Longitude, metadata.Location!.Value.Longitude, 3);
        Assert.Equal(["sunset", "travel", "beach"], metadata.Keywords);
        Assert.Equal("A red sky", metadata.AltText);
    }

    [Fact]
    public async Task ReadAsync_Pdf_ReturnsDocumentInfoWithoutThrowing()
    {
        var path = TestFixtures.CreatePdf(_dir.File("doc.pdf"), "Quarterly Report", "Jane Doe", "finance, q3");

        var metadata = await _service.ReadAsync(path, Ct);

        Assert.Equal("Quarterly Report", metadata.Find("Pdf.Title")?.Value);
        Assert.Equal("Jane Doe", metadata.Find("Pdf.Author")?.Value);
        Assert.Equal("1.7", metadata.Find("Pdf.Version")?.Value);
        Assert.Equal(["finance", "q3"], metadata.Keywords);
    }

    [Fact]
    public async Task ReadAsync_DamagedFile_ReturnsGeneralFactsOnly()
    {
        var path = _dir.File("broken.jpg");
        await File.WriteAllBytesAsync(path, [0xFF, 0xD8, 0xFF, 0xE1, 0x00, 0x02, 0x13, 0x37], Ct);

        var metadata = await _service.ReadAsync(path, Ct);

        Assert.Equal(8, metadata.FileSizeBytes);
        Assert.Contains(metadata.Entries, e => e.DisplayName == "Name" && e.Value == "broken.jpg");
        Assert.Null(metadata.Location);
    }

    [Fact]
    public async Task RemoveLocationAsync_Jpeg_RemovesAllGpsAndKeepsPixelDataBitIdentical()
    {
        var path = TestFixtures.CreateImage(_dir.File("gps.jpg"), MagickFormat.Jpeg, xmpKeywords: ["keep"], xmpGps: true);
        var pixelsBefore = TestFixtures.DecodePixels(path);
        var bytesBefore = await File.ReadAllBytesAsync(path, Ct);

        await _service.RemoveLocationAsync(path, Ct);

        var metadata = await _service.ReadAsync(path, Ct);
        Assert.Null(metadata.Location);
        Assert.Empty(metadata.GetEntries(MetadataNamespace.Gps));
        Assert.DoesNotContain(metadata.GetEntries(MetadataNamespace.Xmp), e => e.Key.Contains("GPS", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(metadata.GetEntries(MetadataNamespace.Tiff), e => e.DisplayName == "Make" && e.Value == "PreviewCloneCam");
        Assert.Equal(["keep"], metadata.Keywords);

        Assert.Equal(pixelsBefore, TestFixtures.DecodePixels(path));
        var bytesAfter = await File.ReadAllBytesAsync(path, Ct);
        Assert.True(
            bytesBefore.AsSpan(JpegSegmentSplicer.GetBodyStart(bytesBefore)).SequenceEqual(bytesAfter.AsSpan(JpegSegmentSplicer.GetBodyStart(bytesAfter))),
            "The entropy-coded JPEG data must be byte-identical.");
        Assert.Empty(Directory.GetFiles(_dir.Path, "*.tmp"));
    }

    [Fact]
    public async Task RemoveLocationAsync_Png_RemovesGpsLosslessly()
    {
        var path = TestFixtures.CreateImage(_dir.File("gps.png"), MagickFormat.Png, xmpGps: true, xmpDescription: "harbour");
        var pixelsBefore = TestFixtures.DecodePixels(path);
        Assert.NotNull((await _service.ReadAsync(path, Ct)).Location);

        await _service.RemoveLocationAsync(path, Ct);

        var snapshot = MetadataService.ReadSnapshot(path);
        Assert.False(snapshot.HasExifGps);
        Assert.False(snapshot.HasXmpGps);
        Assert.Null(snapshot.Metadata.Location);
        Assert.Equal("harbour", snapshot.Metadata.AltText);
        Assert.Equal(pixelsBefore, TestFixtures.DecodePixels(path));
    }

    [Fact]
    public async Task WriteKeywordsAsync_Jpeg_WritesXmpAndIptcAndKeepsPixelsAcrossRepeatedEdits()
    {
        var path = TestFixtures.CreateImage(_dir.File("kw.jpg"), MagickFormat.Jpeg, iptcKeywords: ["old"]);
        var pixelsBefore = TestFixtures.DecodePixels(path);

        await _service.WriteKeywordsAsync(path, ["Alpha", " beta ", "alpha", ""], Ct);
        var first = MetadataService.ReadSnapshot(path);
        Assert.Equal(["Alpha", "beta"], first.XmpKeywords);
        Assert.Equal(["Alpha", "beta"], first.IptcKeywords);
        Assert.Equal(["Alpha", "beta"], first.Metadata.Keywords);

        // The first write added metadata padding, so the second edit can take the in-place path.
        await _service.WriteKeywordsAsync(path, ["gamma"], Ct);
        var second = MetadataService.ReadSnapshot(path);
        Assert.Equal(["gamma"], second.Metadata.Keywords);
        Assert.NotNull(second.Metadata.Location);
        Assert.Equal(pixelsBefore, TestFixtures.DecodePixels(path));
    }

    [Fact]
    public async Task WriteAltTextAsync_Jpeg_RoundTripsAndClears()
    {
        var path = TestFixtures.CreateImage(_dir.File("alt.jpg"), MagickFormat.Jpeg, withGps: false);
        var pixelsBefore = TestFixtures.DecodePixels(path);

        await _service.WriteAltTextAsync(path, "Two dogs on a beach", Ct);
        var written = MetadataService.ReadSnapshot(path);
        Assert.Equal("Two dogs on a beach", written.XmpDescription);
        Assert.Equal("Two dogs on a beach", written.ExifDescription);
        Assert.Equal("Two dogs on a beach", written.Metadata.AltText);

        await _service.WriteAltTextAsync(path, null, Ct);
        var cleared = MetadataService.ReadSnapshot(path);
        Assert.Null(cleared.Metadata.AltText);
        Assert.Equal(pixelsBefore, TestFixtures.DecodePixels(path));
    }

    [Fact]
    public async Task WriteKeywordsAndAltText_Tiff_RoundTripLosslessly()
    {
        var path = TestFixtures.CreateImage(_dir.File("scan.tif"), MagickFormat.Tiff, withGps: false);
        var pixelsBefore = TestFixtures.DecodePixels(path);

        await _service.WriteKeywordsAsync(path, ["archive", "scan"], Ct);
        await _service.WriteAltTextAsync(path, "Scanned letter", Ct);

        var metadata = await _service.ReadAsync(path, Ct);
        Assert.Equal(["archive", "scan"], metadata.Keywords);
        Assert.Equal("Scanned letter", metadata.AltText);
        Assert.Equal(pixelsBefore, TestFixtures.DecodePixels(path));
    }

    [Fact]
    public async Task WriteKeywordsAndAltText_Png_RoundTripLosslessly()
    {
        var path = TestFixtures.CreateImage(_dir.File("shot.png"), MagickFormat.Png, withGps: false);
        var pixelsBefore = TestFixtures.DecodePixels(path);

        await _service.WriteKeywordsAsync(path, ["screenshot", "ui"], Ct);
        await _service.WriteAltTextAsync(path, "Settings window", Ct);

        var metadata = await _service.ReadAsync(path, Ct);
        Assert.Equal(["screenshot", "ui"], metadata.Keywords);
        Assert.Equal("Settings window", metadata.AltText);
        Assert.Equal(pixelsBefore, TestFixtures.DecodePixels(path));
    }

    [Fact]
    public async Task Writes_UnsupportedFormats_ThrowNotSupportedAndLeaveFileUntouched()
    {
        var gif = TestFixtures.CreateImage(_dir.File("anim.gif"), MagickFormat.Gif, withGps: false);
        var pdf = TestFixtures.CreatePdf(_dir.File("doc.pdf"), "T", "A", "k");
        var gifBytes = await File.ReadAllBytesAsync(gif, Ct);

        await Assert.ThrowsAsync<NotSupportedException>(() => _service.WriteKeywordsAsync(gif, ["x"], Ct));
        await Assert.ThrowsAsync<NotSupportedException>(() => _service.RemoveLocationAsync(pdf, Ct));
        await Assert.ThrowsAsync<FileNotFoundException>(() => _service.WriteAltTextAsync(_dir.File("missing.jpg"), "x", Ct));
        Assert.Equal(gifBytes, await File.ReadAllBytesAsync(gif, Ct));
    }

    [Fact]
    public void CanWrite_ReflectsFormatAndReadOnlyAttribute()
    {
        var jpg = TestFixtures.CreateImage(_dir.File("ro.jpg"), MagickFormat.Jpeg, withGps: false);
        Assert.True(MetadataService.CanWrite(jpg));
        Assert.False(MetadataService.CanWrite(_dir.File("absent.jpg")));
        Assert.False(MetadataService.CanWrite(TestFixtures.CreatePdf(_dir.File("d.pdf"), "a", "b", "c")));

        File.SetAttributes(jpg, FileAttributes.ReadOnly);
        try
        {
            Assert.False(MetadataService.CanWrite(jpg));
        }
        finally
        {
            File.SetAttributes(jpg, FileAttributes.Normal);
        }
    }
}
