using System.Buffers.Binary;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Export;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Export.Tests;

/// <summary>Milestone 2: permanent redaction on save, Adjust Color baking, gain-map handling and HDR markup.</summary>
public sealed class M2SaveExportTests : IDisposable
{
    private static readonly ImageFormatDescriptor Exr = FakeCodecRegistry.Format(WellKnownFormatIds.OpenExr, ".exr", alpha: true, depths: [16]) with { SupportsHdr = true };
    private static readonly ImageFormatDescriptor HdrTiff = TestDocs.Tiff with { SupportsHdr = true };

    private readonly string _folder = TestDocs.NewFolder();
    private readonly FakeCodecRegistry _codecs = new(TestDocs.Jpeg, TestDocs.Png, HdrTiff, Exr);
    private readonly FakePdfEngine _engine = new();
    private readonly FakePdfEditor _editor = new();
    private readonly FakeAdjustmentProcessor _processor = new();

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

    // ---- Permanent redaction ----------------------------------------------------------------------------------------

    [Fact]
    public async Task Save_WithStagedRedactions_AppliesThenSanitizedSaveThenReloads()
    {
        var path = await SeedAsync("doc.pdf", "FAKEPDF:2");
        var doc = TestDocs.Pdf(2, path);
        var pdf = (PdfDocState)doc.Payload;
        var overlayRedaction = Redact(page: 1, new RectD(10, 20, 30, 40));
        doc.Overlay.LoadFrom([TestDocs.Note(0), overlayRedaction]);
        pdf.StagedRedactions.Add(new RedactionRect(Guid.NewGuid(), pdf.PageOrder[0].Id, new RectD(1, 1, 5, 5)));
        await TestDocs.MakeDirtyAsync(doc);
        var redactor = new FakeRedactionService(_editor.Calls);
        var oldHandle = (FakePdfHandle)doc.EngineHandle!;

        var result = await Service(redactor).SaveDocumentAsync(doc, default);

        // Annotations first (without the staged boxes), then the scrubber, which redacts a private copy and writes it sanitized.
        Assert.Equal(["annotations:0:1", "redact:2", "save:sanitized"], _editor.Calls.Where(c => !c.StartsWith("annotations:1", StringComparison.Ordinal)));
        Assert.DoesNotContain(oldHandle.Annotations.Values.SelectMany(a => a), r => r.Kind == AnnotationKind.Redact);
        Assert.Empty(_editor.SaveOptions);

        var (rects, options) = redactor.Applied.Single();
        Assert.Contains(rects, r => r.Id == overlayRedaction.Id && r.PageId == pdf.PageOrder[1].Id && r.BoundsInPagePoints == new RectD(10, 20, 30, 40));
        Assert.Equal(pdf.PageOrder.Select(p => p.Id), options.PageOrder!);

        Assert.True(result.RedactionsApplied);
        Assert.True(result.Reloaded);
        Assert.False(result.RequiresReload);
        Assert.True(result.UndoHistoryCleared);
        Assert.False(doc.UndoStack.CanUndo);
        Assert.False(doc.IsDirty);
        Assert.NotSame(oldHandle, doc.EngineHandle);
        Assert.True(oldHandle.IsDisposed);
        Assert.Empty(((PdfDocState)doc.Payload).StagedRedactions);
        Assert.DoesNotContain(doc.Overlay.ToAnnotationRecords(), r => r.Kind == AnnotationKind.Redact);
    }

    [Fact]
    public async Task Save_WithStagedRedactions_WhenTheWriteFails_LeavesTheDocumentAsItWas()
    {
        var path = await SeedAsync("doc.pdf", "FAKEPDF:2");
        var doc = TestDocs.Pdf(2, path);
        var pdf = (PdfDocState)doc.Payload;
        pdf.StagedRedactions.Add(new RedactionRect(Guid.NewGuid(), pdf.PageOrder[0].Id, new RectD(1, 1, 5, 5)));
        await TestDocs.MakeDirtyAsync(doc);
        var redactor = new FakeRedactionService(_editor.Calls) { FailWrite = true };
        var oldHandle = (FakePdfHandle)doc.EngineHandle!;

        await Assert.ThrowsAsync<IOException>(() => Service(redactor).SaveDocumentAsync(doc, default));

        Assert.Equal("FAKEPDF:2", await File.ReadAllTextAsync(path));
        Assert.Same(oldHandle, doc.EngineHandle);
        Assert.False(oldHandle.IsDisposed);
        Assert.Single(pdf.StagedRedactions);
        Assert.True(doc.IsDirty);
        Assert.True(doc.UndoStack.CanUndo);
    }

    [Fact]
    public async Task Save_WithStagedRedactions_OnAnEncryptedPdf_ReloadsWithTheOpenPassword()
    {
        var path = await SeedAsync("locked.pdf", "FAKEPDF:1");
        var doc = TestDocs.Pdf(1, path);
        ((FakePdfHandle)doc.EngineHandle!).OpenPassword = "s3cret";
        var pdf = (PdfDocState)doc.Payload;
        pdf.StagedRedactions.Add(new RedactionRect(Guid.NewGuid(), pdf.PageOrder[0].Id, new RectD(1, 1, 5, 5)));
        await TestDocs.MakeDirtyAsync(doc);

        var result = await Service(new FakeRedactionService(_editor.Calls)).SaveDocumentAsync(doc, default);

        Assert.True(result.Reloaded);
        Assert.Equal("s3cret", _engine.OpenPasswords.Single());
        Assert.False(doc.UndoStack.CanUndo);
    }

    [Fact]
    public async Task Save_WithoutStagedRedactions_NeverCallsTheScrubber()
    {
        var path = await SeedAsync("plain.pdf", "FAKEPDF:1");
        var doc = TestDocs.Pdf(1, path);
        doc.Overlay.LoadFrom([TestDocs.Note(0)]);
        await TestDocs.MakeDirtyAsync(doc);
        var redactor = new FakeRedactionService(_editor.Calls);
        var handle = doc.EngineHandle;

        var result = await Service(redactor).SaveDocumentAsync(doc, default);

        Assert.Empty(redactor.Applied);
        Assert.Equal(["annotations:0:1", "save"], _editor.Calls);
        Assert.False(_editor.SaveOptions.Single().Sanitize);
        Assert.False(result.RedactionsApplied);
        Assert.False(result.RequiresReload);
        Assert.Same(handle, doc.EngineHandle);
    }

    [Fact]
    public async Task Save_WithStagedRedactionsButNoScrubber_RefusesAndWritesNothing()
    {
        var path = await SeedAsync("secret.pdf", "ORIGINAL");
        var doc = TestDocs.Pdf(1, path);
        doc.Overlay.LoadFrom([Redact(0, new RectD(0, 0, 10, 10))]);
        await TestDocs.MakeDirtyAsync(doc);

        await Assert.ThrowsAsync<NotSupportedException>(() => Service(redaction: null).SaveAsync(doc, default));

        Assert.Equal("ORIGINAL", await File.ReadAllTextAsync(path));
        Assert.DoesNotContain("save", _editor.Calls);
        Assert.True(doc.IsDirty);
    }

    [Fact]
    public async Task SaveAs_CleanDocumentWithStagedRedactions_IsRedactedNotCopied()
    {
        var path = await SeedAsync("clean.pdf", "FAKEPDF:1");
        var doc = TestDocs.Pdf(1, path);
        var pdf = (PdfDocState)doc.Payload;
        pdf.StagedRedactions.Add(new RedactionRect(Guid.NewGuid(), pdf.PageOrder[0].Id, new RectD(5, 5, 5, 5)));
        Assert.False(doc.IsDirty);
        var redactor = new FakeRedactionService(_editor.Calls);
        var target = Path.Combine(_folder, "copy.pdf");

        var result = await Service(redactor).SaveDocumentAsAsync(doc, target, default);

        Assert.Single(redactor.Applied);
        Assert.Contains("save:sanitized", _editor.Calls);
        Assert.Equal(Path.GetFullPath(target), doc.FilePath);
        Assert.True(result.Reloaded);
        Assert.Equal("FAKEPDF:1", await File.ReadAllTextAsync(target));
    }

    [Fact]
    public async Task Save_WithReloadDisabled_TellsTheCallerToReload()
    {
        var path = await SeedAsync("manual.pdf", "FAKEPDF:1");
        var doc = TestDocs.Pdf(1, path);
        doc.Overlay.LoadFrom([Redact(0, new RectD(0, 0, 10, 10))]);
        await TestDocs.MakeDirtyAsync(doc);
        var service = Service(new FakeRedactionService(_editor.Calls));
        service.ReloadAfterRedaction = false;
        var handle = doc.EngineHandle;

        var result = await service.SaveDocumentAsync(doc, default);

        Assert.True(result.RequiresReload);
        Assert.False(result.Reloaded);
        Assert.Same(handle, doc.EngineHandle);
        Assert.True(DocumentPersistenceService.HasStagedRedactions(doc));
    }

    // ---- Adjust Color and gain maps on save ----------------------------------------------------------------------

    [Fact]
    public async Task SaveImage_BakesAdjustmentsThroughTheProcessor()
    {
        var path = await SeedAsync("photo.png", "x");
        var doc = TestDocs.Image(path, formatId: WellKnownFormatIds.Png);
        var image = (ImageDocState)doc.Payload;
        var stack = new GpuAdjustmentStack { Exposure = 1f };
        image.Adjustments = stack;
        await TestDocs.MakeDirtyAsync(doc);
        var baked = ImageFrameBuffer.CreateFilled(8, 4, 1, 2, 3, 255);
        _processor.Output = baked;

        await Service().SaveAsync(doc, default);

        var call = Assert.Single(_processor.Calls);
        Assert.Same(image.Frames[0], call.Source);
        Assert.Equal(stack, call.Stack);
        Assert.Null(call.GainMap);
        Assert.Equal(1.0, call.Headroom);
        Assert.Same(baked, _codecs.Encodes.Single().Frames[0]);
        Assert.Same(stack, image.Adjustments);
    }

    [Fact]
    public async Task SaveImage_WithIdentityAdjustments_SkipsTheProcessor()
    {
        var path = await SeedAsync("plain.png", "x");
        var doc = TestDocs.Image(path, formatId: WellKnownFormatIds.Png);
        await TestDocs.MakeDirtyAsync(doc);

        await Service().SaveAsync(doc, default);

        Assert.Empty(_processor.Calls);
        Assert.Same(((ImageDocState)doc.Payload).Frames[0], _codecs.Encodes.Single().Frames[0]);
    }

    [Fact]
    public async Task SaveJpegWithGainMap_NoPixelEdits_RemuxesTheOriginalMap()
    {
        var path = await SeedAsync("ultra.jpg", "x");
        var doc = GainMapDocument(path, out var gainMap);
        await TestDocs.MakeDirtyAsync(doc);

        var result = await Service().SaveDocumentAsync(doc, default);

        var encode = _codecs.Encodes.Single();
        Assert.Same(gainMap, encode.Options.GainMap);
        Assert.True(encode.Options.GainMap!.CanRemux);
        Assert.Equal(8, encode.Options.BitDepth);
        Assert.Same(((ImageDocState)doc.Payload).Frames[0], encode.Frames[0]);
        Assert.Empty(_processor.Calls);
        Assert.Equal(ExportHdrSupport.GainMap, result.Hdr);
    }

    [Fact]
    public async Task SaveJpegWithGainMap_Adjusted_BakesSdrBaseAndKeepsTheMap()
    {
        var path = await SeedAsync("edited.jpg", "x");
        var doc = GainMapDocument(path, out var gainMap);
        ((ImageDocState)doc.Payload).Adjustments = new GpuAdjustmentStack { Contrast = 0.4f };
        await TestDocs.MakeDirtyAsync(doc);

        await Service().SaveAsync(doc, default);

        var call = Assert.Single(_processor.Calls);
        Assert.Null(call.GainMap);
        Assert.Equal(1.0, call.Headroom);
        Assert.Same(gainMap, _codecs.Encodes.Single().Options.GainMap);
    }

    [Fact]
    public async Task SaveGainMapImage_AsFloatFormat_BakesTheMapAtPeakHeadroom()
    {
        var path = await SeedAsync("ultra.jpg", "x");
        var doc = GainMapDocument(path, out var gainMap);
        await TestDocs.MakeDirtyAsync(doc);

        var result = await Service().SaveDocumentAsAsync(doc, Path.Combine(_folder, "hdr.exr"), default);

        var call = Assert.Single(_processor.Calls);
        Assert.Same(gainMap, call.GainMap);
        Assert.Equal(4.0, call.Headroom, 9); // 2^HdrCapacityMax
        var encode = _codecs.Encodes.Single();
        Assert.Null(encode.Options.GainMap);
        Assert.Equal(PixelFormatKind.Rgba16Float, encode.Frames[0].Format);
        Assert.Equal(16, encode.Options.BitDepth);
        Assert.Equal(ExportHdrSupport.FloatPixels, result.Hdr);
    }

    [Fact]
    public async Task SaveGainMapImage_AsPng_WritesTheSdrBaseWithoutTheMap()
    {
        var path = await SeedAsync("ultra.jpg", "x");
        var doc = GainMapDocument(path, out _);
        await TestDocs.MakeDirtyAsync(doc);

        var result = await Service().SaveDocumentAsAsync(doc, Path.Combine(_folder, "flat.png"), default);

        Assert.Empty(_processor.Calls);
        Assert.Null(_codecs.Encodes.Single().Options.GainMap);
        Assert.Equal(ExportHdrSupport.SdrOnly, result.Hdr);
    }

    [Fact]
    public async Task SaveJpeg_GainMapWithWrongAspect_IsDropped()
    {
        var path = await SeedAsync("rotated.jpg", "x");
        var doc = GainMapDocument(path, out _, mapWidth: 2, mapHeight: 4);
        await TestDocs.MakeDirtyAsync(doc);

        var result = await Service().SaveDocumentAsync(doc, default);

        Assert.Null(_codecs.Encodes.Single().Options.GainMap);
        Assert.Equal(ExportHdrSupport.SdrOnly, result.Hdr);
    }

    // ---- Export ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ExportJpegWithGainMap_AdjustedBaseAndOriginalMap()
    {
        var doc = GainMapDocument(null, out var gainMap);
        ((ImageDocState)doc.Payload).Adjustments = new GpuAdjustmentStack { Saturation = 0.5f };
        var service = new ExportService(_codecs, adjustments: _processor);

        var result = await service.ExportAsync(new ExportJobSpec(doc, WellKnownFormatIds.Jpeg, Path.Combine(_folder, "out.jpg")), null, default);

        Assert.Equal(ExportStatus.Succeeded, result.Status);
        var call = Assert.Single(_processor.Calls);
        Assert.Null(call.GainMap);
        Assert.Same(gainMap, _codecs.Encodes.Single().Options.GainMap);
    }

    [Fact]
    public void GetHdrSupport_ReportsPerFormatAndBitDepth()
    {
        var service = new ExportService(_codecs);
        var hdr = GainMapDocument(null, out _);
        var sdr = TestDocs.Image(null);

        Assert.Equal(ExportHdrSupport.GainMap, service.GetHdrSupport(hdr, WellKnownFormatIds.Jpeg));
        Assert.Equal(ExportHdrSupport.FloatPixels, service.GetHdrSupport(hdr, WellKnownFormatIds.OpenExr));
        Assert.Equal(ExportHdrSupport.FloatPixels, service.GetHdrSupport(hdr, WellKnownFormatIds.Tiff, 16));
        Assert.Equal(ExportHdrSupport.SdrOnly, service.GetHdrSupport(hdr, WellKnownFormatIds.Tiff, 8));
        Assert.Equal(ExportHdrSupport.SdrOnly, service.GetHdrSupport(hdr, WellKnownFormatIds.Png));
        Assert.Equal(ExportHdrSupport.SdrOnly, service.GetHdrSupport(hdr, WellKnownFormatIds.Pdf));
        Assert.Equal(ExportHdrSupport.NotApplicable, service.GetHdrSupport(sdr, WellKnownFormatIds.Jpeg));
        Assert.Equal(ExportHdrSupport.NotApplicable, service.GetHdrSupport(TestDocs.Pdf(1), WellKnownFormatIds.Png));
        Assert.True(service.CanFormatStoreHdr(WellKnownFormatIds.OpenExr));
        Assert.True(service.CanFormatStoreHdr(WellKnownFormatIds.Jpeg));
        Assert.False(service.CanFormatStoreHdr(WellKnownFormatIds.Png));
        Assert.True(ExportHdrSupport.GainMap.PreservesHdr());
        Assert.True(ExportHdrSupport.SdrOnly.LosesHdr());
    }

    // ---- HDR markup ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task HdrMarkup_IsLinearisedAndLeavesHighlightsAlone()
    {
        // A 4x1 HDR frame at 4.0 (two stops over SDR white); markup paints sRGB (188, 188, 188) over x = 0..1.
        var frame = FloatFrame(4, 1, 4.0f);
        var doc = new PreviewDocument(new ImageDocState([frame]) { SourceFormatId = WellKnownFormatIds.OpenExr, IsHdrContent = true }, null);
        var rasterizer = new SolidRectRasterizer(0, 0, 2, 1, new ColorRgba(188, 188, 188, 255));
        var service = new ExportService(_codecs, rasterizer: rasterizer);

        var result = await service.ExportAsync(new ExportJobSpec(doc, WellKnownFormatIds.OpenExr, Path.Combine(_folder, "marked.exr")) { BitDepth = 16 }, null, default);

        Assert.Equal(ExportStatus.Succeeded, result.Status);
        Assert.Equal([PixelFormatKind.Bgra8Premultiplied], rasterizer.SeenFormats); // drawn on a transparent 8-bit layer
        var written = _codecs.Encodes.Single().Frames[0];
        Assert.Equal(PixelFormatKind.Rgba16Float, written.Format);
        var expected = ColorSpaces.SrgbToLinear(188 / 255.0); // ≈ 0.503, not the raw 0.737
        Assert.Equal(expected, ReadHalf(written, 0, 0), 2);
        Assert.Equal(1.0, ReadHalf(written, 1, 3), 3);
        Assert.Equal(4.0, ReadHalf(written, 3, 0), 3);
        Assert.Equal(4.0, ReadHalf(frame, 0, 0), 3); // the document is untouched
    }

    [Fact]
    public void HdrMarkup_TranslucentMarkupBlendsInLinearLight()
    {
        var frame = FloatFrame(1, 1, 2.0f);
        var layer = ImageFrameBuffer.Create(1, 1, PixelFormatKind.Bgra8Premultiplied);
        var px = layer.GetPixel(0, 0);
        px[2] = 128; // red 255 at alpha 128, premultiplied
        px[3] = 128;

        var result = Internal.LinearMarkupCompositor.Composite(frame, layer);

        var a = 128 / 255.0;
        var red = ColorSpaces.SrgbToLinear(Math.Min(1.0, 128 / 128.0));
        Assert.Equal((red * a) + (2.0 * (1 - a)), ReadHalf(result, 0, 0), 2);
        Assert.Equal(2.0 * (1 - a), ReadHalf(result, 0, 1), 2);
        Assert.Equal(1.0, ReadHalf(result, 0, 3), 3);
    }

    // ---- helpers ----------------------------------------------------------------------------------------------------

    private static AnnotationRecord Redact(int page, RectD bounds)
        => new(Guid.NewGuid(), AnnotationKind.Redact, page, bounds, ColorRgba.Black, ColorRgba.Black, 0, null, null, null, null, null, null, false);

    private static PreviewDocument GainMapDocument(string? path, out GainMapImage gainMap, int mapWidth = 4, int mapHeight = 2)
    {
        gainMap = new GainMapImage(
            ImageFrameBuffer.Create(mapWidth, mapHeight, PixelFormatKind.Gray8),
            new GainMapMetadata(new GainMapChannel(0, 2), 0, 2),
            [1, 2, 3],
            [4, 5]);
        var doc = TestDocs.Image(path);
        var image = (ImageDocState)doc.Payload;
        image.GainMap = gainMap;
        image.IsHdrContent = true;
        return doc;
    }

    private static ImageFrameBuffer FloatFrame(int width, int height, float value)
    {
        var frame = ImageFrameBuffer.Create(width, height, PixelFormatKind.Rgba16Float);
        for (var x = 0; x < width; x++)
        {
            var px = frame.GetPixel(x, 0);
            BinaryPrimitives.WriteHalfLittleEndian(px, (Half)value);
            BinaryPrimitives.WriteHalfLittleEndian(px[2..], (Half)value);
            BinaryPrimitives.WriteHalfLittleEndian(px[4..], (Half)value);
            BinaryPrimitives.WriteHalfLittleEndian(px[6..], (Half)1f);
        }

        return frame;
    }

    private static double ReadHalf(ImageFrameBuffer frame, int x, int channel)
        => (double)BinaryPrimitives.ReadHalfLittleEndian(frame.GetPixel(x, 0)[(channel * 2)..]);

    private DocumentPersistenceService Service(IPdfRedactionService? redaction = null)
        => new(_codecs, _engine, _editor, [(IDocumentEngine)_engine], redaction: redaction, adjustments: _processor);

    private async Task<string> SeedAsync(string name, string content)
    {
        var path = Path.Combine(_folder, name);
        await File.WriteAllTextAsync(path, content);
        return path;
    }
}
