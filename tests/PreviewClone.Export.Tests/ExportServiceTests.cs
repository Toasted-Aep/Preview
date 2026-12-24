using PreviewClone.Core.Abstractions.Export;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;

namespace PreviewClone.Export.Tests;

public sealed class ExportServiceTests : IDisposable
{
    private readonly string _folder = TestDocs.NewFolder();
    private readonly FakeCodecRegistry _codecs = TestDocs.Codecs();
    private readonly FakePdfEngine _engine = new();
    private readonly FakePdfEditor _editor = new();
    private readonly FakePdfFactory _factory = new();

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void GetFormats_ImageStandard_ListsOnlyEncodableStandardFormatsInSpecOrder()
    {
        var formats = Service().GetFormats(DocumentKind.Image, includeExtended: false);

        // HEIC is decode-only in the fake registry; extended codecs stay hidden without Alt.
        Assert.Equal(["jpeg", "pdf", "png", "tiff"], formats.Select(f => f.Id));
        Assert.All(formats, f => Assert.Equal(CodecTier.Standard, f.Tier));
        Assert.Equal("JPEG", formats[0].DisplayName);
        Assert.Equal(".jpg", formats[0].Extension);
        Assert.True(formats.Single(f => f.Id == "pdf").IsPdf);
    }

    [Fact]
    public void GetFormats_IncludeExtended_AppendsExtendedCodecsAfterStandard()
    {
        var formats = Service().GetFormats(DocumentKind.Image, includeExtended: true);

        Assert.Equal(["jpeg", "pdf", "png", "tiff", "gif", "bmp", "dds"], formats.Select(f => f.Id));
        Assert.All(formats.Skip(4), f => Assert.Equal(CodecTier.Extended, f.Tier));
    }

    [Fact]
    public void GetFormats_DependOnRegisteredPorts()
    {
        var imagesOnly = new ExportService(_codecs);
        Assert.Empty(imagesOnly.GetFormats(DocumentKind.Pdf, includeExtended: true));
        Assert.DoesNotContain(imagesOnly.GetFormats(DocumentKind.Image, false), f => f.IsPdf);

        var pdf = Service().GetFormats(DocumentKind.Pdf, includeExtended: false);
        Assert.Equal(["jpeg", "pdf", "png", "tiff"], pdf.Select(f => f.Id));
        Assert.False(pdf.Single(f => f.IsPdf).SupportsDpi);
        Assert.Empty(Service().GetFormats(DocumentKind.Scene3D, includeExtended: true));
    }

    [Fact]
    public async Task Export_ImageToImage_EncodesWithRequestedOptionsAndLeavesNoTempFiles()
    {
        var output = Path.Combine(_folder, "out.jpg");
        var doc = TestDocs.Image(null);

        var result = await Service().ExportAsync(new ExportJobSpec(doc, "jpeg", output, Quality: 0.4, IncludeAlpha: true, BitDepth: 16), null, default);

        Assert.Equal(ExportStatus.Succeeded, result.Status);
        Assert.Equal(output, result.OutputPath);
        Assert.Equal(new FileInfo(output).Length, result.BytesWritten);
        var options = Assert.Single(_codecs.Encodes).Options;
        Assert.Equal(0.4, options.Quality, 6);
        Assert.False(options.IncludeAlpha); // JPEG has no alpha channel.
        Assert.Equal(8, options.BitDepth); // 16-bit is not offered by JPEG.
        Assert.Equal(300, options.DpiX);
        Assert.Equal([output], Directory.GetFiles(_folder));
    }

    [Fact]
    public async Task Export_ImageToPdf_UsesDocumentFactoryAtImageResolution()
    {
        var output = Path.Combine(_folder, "out.pdf");

        var result = await Service().ExportAsync(new ExportJobSpec(TestDocs.Image(null), "pdf", output), null, default);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal((1, 300d), Assert.Single(_factory.Calls));
        Assert.Equal("FAKEPDF:1", await File.ReadAllTextAsync(output));
    }

    [Fact]
    public async Task Export_PdfToPdf_WritesOverlayThenSavesWholeDocumentOrExtractsSubset()
    {
        var doc = TestDocs.Pdf(3);
        doc.Overlay.LoadFrom([TestDocs.Note(1)]);

        var whole = await Service().ExportAsync(new ExportJobSpec(doc, "pdf", Path.Combine(_folder, "all.pdf")), null, default);
        var subset = await Service().ExportAsync(new ExportJobSpec(doc, "pdf", Path.Combine(_folder, "part.pdf"), PageIndices: [2, 0]), null, default);

        Assert.True(whole.Succeeded && subset.Succeeded);
        Assert.Equal(["annotations:1:1", "save", "annotations:1:1", "extract:2,0"], _editor.Calls);
        Assert.Equal("FAKEPDF:2", await File.ReadAllTextAsync(Path.Combine(_folder, "part.pdf")));
    }

    [Fact]
    public async Task Export_EncryptedPdf_GoesThroughSecurityServiceOrIsNotSupported()
    {
        var security = new FakePdfSecurity(available: true);
        var options = new PdfEncryptionOptions("open", null, PdfPermissions.None);
        var output = Path.Combine(_folder, "locked.pdf");

        var ok = await Service(security).ExportAsync(new ExportJobSpec(TestDocs.Pdf(1), "pdf", output, Encryption: options), null, default);
        var unavailable = await Service(new FakePdfSecurity(false)).ExportAsync(new ExportJobSpec(TestDocs.Pdf(1), "pdf", Path.Combine(_folder, "x.pdf"), Encryption: options), null, default);

        Assert.True(ok.Succeeded, ok.Message);
        Assert.Same(options, Assert.Single(security.Encryptions));
        Assert.Equal("FAKEPDF:1:ENCRYPTED", await File.ReadAllTextAsync(output));
        Assert.Equal(ExportStatus.NotSupported, unavailable.Status);
        Assert.Contains("QPDF", unavailable.Message, StringComparison.Ordinal);
        Assert.Equal([output], Directory.GetFiles(_folder));
    }

    [Fact]
    public async Task Export_PdfToImage_RendersEachPageForExportIntoNumberedFiles()
    {
        var doc = TestDocs.Pdf(3);
        var handle = (FakePdfHandle)doc.EngineHandle!;

        var result = await Service().ExportAsync(new ExportJobSpec(doc, "png", Path.Combine(_folder, "page.png"), Dpi: 144), null, default);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(3, handle.Renders.Count);
        Assert.All(handle.Renders, r =>
        {
            Assert.Equal(PdfRenderPurpose.Export, r.Purpose);
            Assert.Equal(2.0, r.PixelsPerPoint, 6);
        });
        Assert.Equal(["page-1.png", "page-2.png", "page-3.png"], Directory.GetFiles(_folder).Select(Path.GetFileName).Order());
        Assert.Equal(1224, _codecs.Encodes[0].Frames[0].Width); // 612 pt at 144 dpi.
        Assert.Equal(Directory.GetFiles(_folder).Sum(f => new FileInfo(f).Length), result.BytesWritten);
    }

    [Fact]
    public async Task Export_PdfToMultiFrameFormat_WritesOneFileWithAllSelectedPages()
    {
        var output = Path.Combine(_folder, "pages.tif");

        var result = await Service().ExportAsync(new ExportJobSpec(TestDocs.Pdf(4), "tiff", output, Dpi: 36, PageIndices: [3, 1]), null, default);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(2, Assert.Single(_codecs.Encodes).Frames.Count);
        Assert.Equal([output], Directory.GetFiles(_folder));
    }

    [Theory]
    [InlineData("jpeg", PdfExportFilter.Sepia)]
    [InlineData("webp", PdfExportFilter.None)]
    public async Task Export_UnsupportedFilterOrFormat_IsNotSupported(string formatId, PdfExportFilter filter)
    {
        var result = await Service().ExportAsync(new ExportJobSpec(TestDocs.Image(null), formatId, Path.Combine(_folder, "x.out"), PdfFilter: filter), null, default);

        Assert.Equal(ExportStatus.NotSupported, result.Status);
        Assert.False(string.IsNullOrWhiteSpace(result.Message));
        Assert.Empty(Directory.GetFiles(_folder));
    }

    [Fact]
    public async Task Export_CancelledMidEncode_ReturnsCancelledAndLeavesNoFile()
    {
        using var cts = new CancellationTokenSource();
        _codecs.BeforeEncode = _ => cts.Cancel();

        var result = await Service().ExportAsync(new ExportJobSpec(TestDocs.Image(null), "png", Path.Combine(_folder, "x.png")), null, cts.Token);

        Assert.Equal(ExportStatus.Cancelled, result.Status);
        Assert.Empty(Directory.GetFiles(_folder));
    }

    [Fact]
    public async Task EstimateSize_MatchesEncodedSizeWithoutWritingOutput()
    {
        var doc = TestDocs.Image(null);
        var output = Path.Combine(_folder, "never.png");
        var image = doc.GetPayload<ImageDocState>();

        var estimate = await Service().EstimateSizeAsync(new ExportJobSpec(doc, "png", output), default);
        var pdfEstimate = await Service().EstimateSizeAsync(new ExportJobSpec(TestDocs.Pdf(5), "pdf", output), default);

        Assert.Equal(FakeCodecRegistry.ExpectedSize(image.Frames, "png"), estimate);
        Assert.Equal("FAKEPDF:5".Length, pdfEstimate);
        Assert.False(File.Exists(output));
        await Assert.ThrowsAsync<NotSupportedException>(() => Service().EstimateSizeAsync(new ExportJobSpec(doc, "jpeg", output, PdfFilter: PdfExportFilter.BlueTone), default));
    }

    [Fact]
    public async Task Batch_AppendNumber_RenamesCollisionsWithExistingFilesAndWithinBatch()
    {
        await File.WriteAllTextAsync(Path.Combine(_folder, "photo.png"), "existing");
        var docs = new[] { TestDocs.Image(@"C:\a\photo.jpg"), TestDocs.Image(@"C:\b\photo.jpg") };

        var result = await Service().ExportBatchAsync(Batch(docs, "png", FileNameConflictPolicy.AppendNumber), null, default);

        Assert.Equal(2, result.SucceededCount);
        Assert.Equal(["photo (2).png", "photo (3).png"], result.Items.Select(i => Path.GetFileName(i.OutputPath)));
        Assert.Equal("existing", await File.ReadAllTextAsync(Path.Combine(_folder, "photo.png")));
    }

    [Theory]
    [InlineData(FileNameConflictPolicy.Skip, ExportStatus.Skipped, "existing")]
    [InlineData(FileNameConflictPolicy.Overwrite, ExportStatus.Succeeded, "FAKE:png:1\n")]
    public async Task Batch_SkipAndOverwritePolicies(FileNameConflictPolicy policy, ExportStatus expected, string expectedPrefix)
    {
        var existing = Path.Combine(_folder, "photo.png");
        await File.WriteAllTextAsync(existing, "existing");

        var result = await Service().ExportBatchAsync(Batch([TestDocs.Image(@"C:\a\photo.jpg")], "png", policy), null, default);

        Assert.Equal(expected, Assert.Single(result.Items).Status);
        Assert.StartsWith(expectedPrefix, await File.ReadAllTextAsync(existing), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Batch_ReportsMonotonicProgressEndingAtOne_AndHandlesMixedKinds()
    {
        var progress = new RecordingProgress();
        var docs = new[] { TestDocs.Image(@"C:\x\one.jpg"), TestDocs.Pdf(2, @"C:\x\two.pdf"), TestDocs.Image(@"C:\x\three.jpg") };

        var result = await Service().ExportBatchAsync(Batch(docs, "tiff", FileNameConflictPolicy.AppendNumber), progress, default);

        Assert.True(result.Items.All(i => i.Succeeded), string.Join("; ", result.Items.Select(i => i.Message)));
        Assert.Equal(["one.tif", "three.tif", "two.tif"], Directory.GetFiles(_folder).Select(Path.GetFileName).Order());
        Assert.NotEmpty(progress.Values);
        Assert.Equal(progress.Values.Order(), progress.Values);
        Assert.Equal(progress.Values.Count, progress.Values.Distinct().Count());
        Assert.Equal(1.0, progress.Values[^1], 9);
        Assert.All(progress.Values, v => Assert.InRange(v, 0, 1));
    }

    [Fact]
    public async Task Batch_Cancellation_MarksCurrentAndRemainingItemsCancelled()
    {
        using var cts = new CancellationTokenSource();
        var encodes = 0;
        _codecs.BeforeEncode = _ =>
        {
            if (++encodes == 2)
            {
                cts.Cancel();
            }
        };
        var docs = Enumerable.Range(1, 4).Select(i => TestDocs.Image($@"C:\x\img{i}.jpg")).ToArray();

        var result = await Service().ExportBatchAsync(Batch(docs, "png", FileNameConflictPolicy.AppendNumber), null, cts.Token);

        Assert.Equal([ExportStatus.Succeeded, ExportStatus.Cancelled, ExportStatus.Cancelled, ExportStatus.Cancelled], result.Items.Select(i => i.Status));
        Assert.Equal(["img1.png"], Directory.GetFiles(_folder).Select(Path.GetFileName));
    }

    private ExportService Service(IPdfSecurityService? security = null) => new(_codecs, _engine, _editor, _factory, security);

    private BatchExportSpec Batch(IReadOnlyList<PreviewDocument> docs, string formatId, FileNameConflictPolicy policy)
        => new(docs, formatId, _folder, new ExportJobSpec(docs[0], formatId, string.Empty), policy);
}
