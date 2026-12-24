using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Overlay;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using static PreviewClone.Core.Tests.TestSupport;

namespace PreviewClone.Core.Tests.Engines;

public sealed class PortContractTests
{
    [Theory]
    [InlineData(VisionCapability.TextRecognition)]
    [InlineData(VisionCapability.ForegroundExtraction)]
    [InlineData(VisionCapability.ObjectExtraction)]
    [InlineData(VisionCapability.ImageDescription)]
    [InlineData(VisionCapability.FormLayoutDetection)]
    public async Task NullVisionService_ReportsUnavailable(VisionCapability capability)
    {
        var readiness = await NullVisionService.Instance.GetReadinessAsync(capability, Ct);
        var ensured = await NullVisionService.Instance.EnsureReadyAsync(capability, null, Ct);

        Assert.Equal(VisionTier.Unavailable, readiness.Tier);
        Assert.False(readiness.IsReady);
        Assert.Equal(capability, readiness.Capability);
        Assert.Contains("Milestone 3", readiness.Reason, StringComparison.Ordinal);
        Assert.Equal(readiness, ensured);
    }

    [Fact]
    public async Task NullScene3DEngine_ClaimsNothingAndRefusesToOpen()
    {
        var engine = new NullScene3DEngine();

        Assert.Equal(DocumentKind.Scene3D, engine.Kind);
        Assert.Empty(engine.SupportedExtensions);
        Assert.False(engine.CanOpen(".usdz", [0x50, 0x4B]));
        var ex = await Assert.ThrowsAsync<NotSupportedException>(() => engine.OpenAsync(new FileDocumentSource(@"C:\a.usdz"), DocumentOpenOptions.Default, Ct));
        Assert.Contains("Milestone 4", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DocumentSources_ExposeDisplayNameAndExtension()
    {
        var file = new FileDocumentSource(@"C:\docs\Report.PDF");
        using var stream = new MemoryStream();
        var fromStream = new StreamDocumentSource(stream, "clip.png");
        var bitmap = new BitmapDocumentSource(ImageFrameBuffer.Create(1, 1, PixelFormatKind.Bgra8Premultiplied), "Screenshot.png");

        Assert.Equal("Report.PDF", file.DisplayName);
        Assert.Equal(".pdf", file.Extension);
        Assert.Equal(".png", fromStream.Extension);
        Assert.Equal("Screenshot.png", bitmap.DisplayName);
        Assert.Throws<ArgumentException>(() => new FileDocumentSource(" "));
        Assert.Throws<ArgumentNullException>(() => new StreamDocumentSource(null!, "x"));
        Assert.Throws<ArgumentNullException>(() => new BitmapDocumentSource(null!, "x"));
    }

    [Fact]
    public void DocumentOpenOptions_NeverPrintsThePassword()
    {
        var options = new DocumentOpenOptions("s3cret", PersistenceMode.ReadOnly);

        Assert.DoesNotContain("s3cret", options.ToString(), StringComparison.Ordinal);
        Assert.Contains("***", options.ToString(), StringComparison.Ordinal);
        Assert.Null(DocumentOpenOptions.Default.Password);
    }

    [Fact]
    public void PasswordRequiredException_DistinguishesMissingAndWrongPassword()
    {
        var missing = new PasswordRequiredException(@"C:\a.pdf", wasPasswordIncorrect: false);
        var wrong = new PasswordRequiredException(@"C:\a.pdf", wasPasswordIncorrect: true);

        Assert.False(missing.WasPasswordIncorrect);
        Assert.True(wrong.WasPasswordIncorrect);
        Assert.Equal(@"C:\a.pdf", wrong.FilePath);
        Assert.NotEqual(missing.Message, wrong.Message);
    }

    [Fact]
    public void PdfEncryptionOptions_ToStringHidesPasswords()
    {
        var options = new PdfEncryptionOptions("open-pw", "owner-pw", PdfPermissions.Print);

        Assert.True(options.HasAnyPassword);
        Assert.DoesNotContain("open-pw", options.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("owner-pw", options.ToString(), StringComparison.Ordinal);
        Assert.Equal("AES-256", PdfEncryptionOptions.Method);
        Assert.False(new PdfEncryptionOptions(null, "", PdfPermissions.All).HasAnyPassword);
    }

    [Fact]
    public void PdfRenderRequest_ComputesPagePixelSize()
    {
        var request = PdfRenderRequest.ForDisplay(0, 2.0);

        Assert.Equal((1224, 1584), request.GetPagePixelSize(new SizeD(612, 792)));
        Assert.Equal(PdfRenderPurpose.Display, request.Purpose);
        Assert.True(request.Flags.HasFlag(PdfRenderFlags.Annotations));
        Assert.Equal((1, 1), (request with { PixelsPerPoint = 0.0001 }).GetPagePixelSize(new SizeD(1, 1)));
        Assert.Equal((2, 2), (request with { PixelsPerPoint = 1 }).GetPagePixelSize(new SizeD(1.2, 2.0000000001)));
    }

    [Fact]
    public void InMemoryOverlay_LoadsClearsAndRaisesChanged()
    {
        var overlay = new InMemoryOverlaySceneGraph();
        var raised = 0;
        overlay.Changed += (_, _) => raised++;
        var record = new AnnotationRecord(
            Guid.NewGuid(), AnnotationKind.Highlight, 0, new RectD(0, 0, 10, 10), ColorRgba.HighlightYellow, null, 1, "note", "me", null, null, null, [new RectD(0, 0, 10, 10)], false);

        overlay.LoadFrom([record]);
        Assert.Equal(1, overlay.Count);
        Assert.False(overlay.IsEmpty);
        Assert.Equal([record], overlay.ToAnnotationRecords());
        Assert.True(record.IsTextMarkup);

        Assert.True(overlay.Remove(record.Id));
        Assert.False(overlay.Remove(record.Id));
        overlay.Add(record);
        overlay.Clear();
        overlay.Clear();

        Assert.True(overlay.IsEmpty);
        Assert.Equal(4, raised);
        Assert.Throws<ArgumentException>(() => overlay.LoadFrom([null!]));
    }

    [Fact]
    public void DocumentMetadata_FindsEntriesCaseInsensitively()
    {
        var metadata = new DocumentMetadata();
        metadata.Entries.Add(new MetadataEntry(MetadataNamespace.Exif, "Exif.Model", "Camera Model", "X100", false));
        metadata.Entries.Add(new MetadataEntry(MetadataNamespace.Gps, "Gps.Latitude", "Latitude", "47.6", true));

        Assert.Equal("X100", metadata.Find("exif.model")?.Value);
        Assert.Null(metadata.Find("missing"));
        Assert.Single(metadata.GetEntries(MetadataNamespace.Gps));
        Assert.True(new GeoLocation(47.6, -122.3, null).IsValid);
    }
}
