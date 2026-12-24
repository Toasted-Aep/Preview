using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Export;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Export.Tests;

/// <summary>
/// M2-DESIGN §4 "Export scrubs too": a PDF with staged redactions is exported through the scrubber (PDF → PDF) or rendered
/// from a redacted private copy (PDF → image); the open document, its staged boxes and its undo history are untouched.
/// </summary>
public sealed class ExportRedactionTests : IDisposable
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

    // ---- PDF → PDF --------------------------------------------------------------------------------------------------

    [Fact]
    public async Task PdfToPdf_WithStagedRedactions_WritesThroughTheScrubber_AndLeavesTheDocumentUntouched()
    {
        var doc = await StagedPdfAsync("contract.pdf", pages: 2);
        var pdf = (PdfDocState)doc.Payload;
        var live = (FakePdfHandle)doc.EngineHandle!;
        var redactor = new FakeRedactionService(_editor.Calls);
        var output = Path.Combine(_folder, "out.pdf");

        var result = await Service(redactor).ExportAsync(new ExportJobSpec(doc, WellKnownFormatIds.Pdf, output), null, default);

        Assert.Equal(ExportStatus.Succeeded, result.Status);
        Assert.Equal("FAKEPDF:2", await File.ReadAllTextAsync(output));

        // Overlay annotations without the staged boxes, then the scrubber writes the redacted copy as the export target.
        Assert.Equal(["annotations:0:1", "redact:2", "save:sanitized"], _editor.Calls);
        Assert.Empty(_editor.SaveOptions);
        Assert.Empty(redactor.AppliedInPlace);
        var written = Assert.Single(redactor.WrittenCopies);
        Assert.Same(live, written.Handle);
        Assert.DoesNotContain(live.Annotations.Values.SelectMany(a => a), r => r.Kind == AnnotationKind.Redact);
        Assert.Equal(pdf.PageOrder.Select(p => p.Id), redactor.Applied.Single().Options.PageOrder!);

        Assert.NotNull(result.RedactionReport);
        Assert.Equal(2, result.RedactionReport!.GlyphsRemoved);
        Assert.False(result.HasRedactionWarnings);
        Assert.Contains("applied permanently", result.Message, StringComparison.Ordinal);
        AssertUntouched(doc, live, stagedCount: 1, overlayRedactions: 1);
        Assert.Empty(_engine.Opened);
    }

    [Fact]
    public async Task PdfToPdf_WithoutStagedRedactions_IsUnchangedAndMakesNoCopy()
    {
        var doc = TestDocs.Pdf(2, Path.Combine(_folder, "plain.pdf"));
        doc.Overlay.LoadFrom([TestDocs.Note(0)]);
        var redactor = new FakeRedactionService([]);
        var output = Path.Combine(_folder, "plain-out.pdf");

        var result = await Service(redactor).ExportAsync(new ExportJobSpec(doc, WellKnownFormatIds.Pdf, output), null, default);

        Assert.Equal(ExportStatus.Succeeded, result.Status);
        Assert.Null(result.RedactionReport);
        Assert.Null(result.Message);
        Assert.Equal(["annotations:0:1", "save"], _editor.Calls);
        Assert.Empty(redactor.Applied);
        Assert.Empty(_engine.Opened);
    }

    [Fact]
    public async Task PdfToPdf_PageSubset_WithStagedRedactions_IsExtractedFromTheRedactedCopy()
    {
        var doc = await StagedPdfAsync("subset.pdf", pages: 3);
        var live = (FakePdfHandle)doc.EngineHandle!;
        live.OpenPassword = "s3cret";
        var redactor = new FakeRedactionService(_editor.Calls);
        var output = Path.Combine(_folder, "subset-out.pdf");

        var result = await Service(redactor).ExportAsync(new ExportJobSpec(doc, WellKnownFormatIds.Pdf, output, PageIndices: [2, 0]), null, default);

        Assert.Equal(ExportStatus.Succeeded, result.Status);
        Assert.NotNull(result.RedactionReport);
        Assert.Equal("FAKEPDF:2", await File.ReadAllTextAsync(output));

        var copyFile = Assert.Single(redactor.WrittenCopies);
        Assert.Same(live, copyFile.Handle);
        Assert.NotEqual(Path.GetFullPath(output), Path.GetFullPath(copyFile.OutputPath));
        Assert.False(File.Exists(copyFile.OutputPath), "The redacted temporary copy must be deleted.");

        var copy = Assert.Single(_engine.Opened);
        var copyHandle = Assert.Single(_engine.OpenedHandles);
        Assert.Same(copyHandle, Assert.Single(_editor.ExtractedFrom));
        Assert.True(copy.IsDisposed);
        Assert.True(copyHandle.IsDisposed);
        Assert.Equal(PersistenceMode.ReadOnly, copy.PersistenceMode);
        Assert.Equal("s3cret", Assert.Single(_engine.OpenPasswords));
        Assert.Contains("extract:2,0", _editor.Calls);
        Assert.Empty(redactor.AppliedInPlace);
        AssertUntouched(doc, live, stagedCount: 1, overlayRedactions: 1);
    }

    [Fact]
    public async Task PdfToPdf_EncryptedWithStagedRedactions_EncryptsTheRedactedOutputWithTheOpenPassword()
    {
        var doc = await StagedPdfAsync("locked.pdf", pages: 1);
        var live = (FakePdfHandle)doc.EngineHandle!;
        live.OpenPassword = "s3cret";
        var redactor = new FakeRedactionService(_editor.Calls);
        var security = new FakePdfSecurity(true);
        var output = Path.Combine(_folder, "locked-out.pdf");
        var encryption = new PdfEncryptionOptions("new-open", null, PdfPermissions.None);

        var result = await Service(redactor, security).ExportAsync(new ExportJobSpec(doc, WellKnownFormatIds.Pdf, output, Encryption: encryption), null, default);

        Assert.Equal(ExportStatus.Succeeded, result.Status);
        Assert.Equal("FAKEPDF:1:ENCRYPTED", await File.ReadAllTextAsync(output));
        Assert.Same(encryption, Assert.Single(security.Encryptions));
        Assert.Equal("s3cret", Assert.Single(security.CurrentPasswords));
        Assert.Single(redactor.WrittenCopies);
        Assert.Empty(redactor.AppliedInPlace);
    }

    [Fact]
    public async Task PdfToPdf_CancelledDuringTheRedaction_WritesNothingAndLeavesTheDocumentUntouched()
    {
        var doc = await StagedPdfAsync("cancel.pdf", pages: 2);
        var live = (FakePdfHandle)doc.EngineHandle!;
        using var cts = new CancellationTokenSource();
        var redactor = new FakeRedactionService(_editor.Calls) { CancelAfterWrite = cts };
        var output = Path.Combine(_folder, "cancel-out.pdf");

        var result = await Service(redactor).ExportAsync(new ExportJobSpec(doc, WellKnownFormatIds.Pdf, output), null, cts.Token);

        Assert.Equal(ExportStatus.Cancelled, result.Status);
        Assert.Null(result.RedactionReport);
        Assert.False(File.Exists(output));
        Assert.Equal([Path.GetFileName(doc.FilePath!)], Directory.GetFiles(_folder).Select(f => Path.GetFileName(f)));
        AssertUntouched(doc, live, stagedCount: 1, overlayRedactions: 1);
    }

    [Fact]
    public async Task StagedRedactions_WithoutARedactionEngine_AreNeverExportedUnscrubbed()
    {
        var doc = await StagedPdfAsync("noengine.pdf", pages: 1);
        var live = (FakePdfHandle)doc.EngineHandle!;
        var service = Service(redaction: null);

        var asPdf = await service.ExportAsync(new ExportJobSpec(doc, WellKnownFormatIds.Pdf, Path.Combine(_folder, "a.pdf")), null, default);
        var asPng = await service.ExportAsync(new ExportJobSpec(doc, WellKnownFormatIds.Png, Path.Combine(_folder, "a.png")), null, default);

        Assert.Equal(ExportStatus.NotSupported, asPdf.Status);
        Assert.Equal(ExportStatus.NotSupported, asPng.Status);
        Assert.Contains("redaction", asPdf.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Path.Combine(_folder, "a.pdf")));
        Assert.False(File.Exists(Path.Combine(_folder, "a.png")));
        Assert.Empty(live.Renders);
        Assert.DoesNotContain(_editor.Calls, c => c.StartsWith("save", StringComparison.Ordinal) || c.StartsWith("annotations", StringComparison.Ordinal));
    }

    // ---- PDF → image ------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(WellKnownFormatIds.Png, 2)]
    [InlineData(WellKnownFormatIds.Tiff, 1)]
    public async Task PdfToImage_WithStagedRedactions_RendersOnlyFromTheRedactedCopy(string formatId, int expectedFiles)
    {
        var doc = await StagedPdfAsync("pages.pdf", pages: 2);
        var live = (FakePdfHandle)doc.EngineHandle!;
        live.OpenPassword = "pw";
        var redactor = new FakeRedactionService(_editor.Calls);
        var extension = formatId == WellKnownFormatIds.Png ? ".png" : ".tif";
        var output = Path.Combine(_folder, "pages" + extension);

        // Through the plain IExportService entry point: the rule does not depend on the caller asking for the report.
        IExportService service = Service(redactor);
        var result = await service.ExportAsync(new ExportJobSpec(doc, formatId, output), null, default);

        Assert.Equal(ExportStatus.Succeeded, result.Status);
        Assert.Contains("applied permanently", result.Message, StringComparison.Ordinal);
        Assert.Empty(live.Renders);
        Assert.Empty(redactor.AppliedInPlace);
        var copyFile = Assert.Single(redactor.WrittenCopies);
        Assert.Same(live, copyFile.Handle);
        Assert.False(File.Exists(copyFile.OutputPath), "The redacted temporary copy must be deleted.");

        var copy = Assert.Single(_engine.Opened);
        var copyHandle = Assert.Single(_engine.OpenedHandles);
        Assert.Equal(PersistenceMode.ReadOnly, copy.PersistenceMode);
        Assert.Equal([0, 1], copyHandle.Renders.Select(r => r.PageIndex));
        Assert.All(copyHandle.Renders, r => Assert.Equal(PdfRenderPurpose.Export, r.Purpose));
        Assert.True(copyHandle.IsDisposed);
        Assert.Equal("pw", Assert.Single(_engine.OpenPasswords));
        Assert.Equal(expectedFiles, Directory.GetFiles(_folder, "pages*" + extension).Length);
        AssertUntouched(doc, live, stagedCount: 1, overlayRedactions: 1);
    }

    [Fact]
    public async Task PdfToImage_WithoutStagedRedactions_RendersTheLiveHandleAndMakesNoCopy()
    {
        var doc = TestDocs.Pdf(1, Path.Combine(_folder, "plain.pdf"));
        var live = (FakePdfHandle)doc.EngineHandle!;
        var redactor = new FakeRedactionService([]);

        var result = await Service(redactor).ExportAsync(new ExportJobSpec(doc, WellKnownFormatIds.Png, Path.Combine(_folder, "plain.png")), null, default);

        Assert.Equal(ExportStatus.Succeeded, result.Status);
        Assert.Null(result.RedactionReport);
        Assert.Single(live.Renders);
        Assert.Empty(redactor.Applied);
        Assert.Empty(_engine.Opened);
    }

    [Fact]
    public async Task PdfToImage_WhenRenderingTheCopyFails_DeletesTheTemporaryCopyAndWritesNothing()
    {
        var doc = await StagedPdfAsync("fails.pdf", pages: 2);
        var live = (FakePdfHandle)doc.EngineHandle!;
        var redactor = new FakeRedactionService(_editor.Calls);
        _engine.OnOpened = h => h.FailRender = true;

        var result = await Service(redactor).ExportAsync(new ExportJobSpec(doc, WellKnownFormatIds.Png, Path.Combine(_folder, "fails.png")), null, default);

        Assert.Equal(ExportStatus.Failed, result.Status);
        Assert.IsType<IOException>(result.Error);
        Assert.Null(result.RedactionReport);
        var copyFile = Assert.Single(redactor.WrittenCopies);
        Assert.False(File.Exists(copyFile.OutputPath), "The redacted temporary copy must be deleted on failure.");
        Assert.True(Assert.Single(_engine.OpenedHandles).IsDisposed);
        Assert.Empty(Directory.GetFiles(_folder, "*.png"));
        Assert.Empty(live.Renders);
        AssertUntouched(doc, live, stagedCount: 1, overlayRedactions: 1);
    }

    [Fact]
    public async Task PdfToImage_CancelledDuringTheRedaction_ReportsCancelledAndDeletesTheTemporaryCopy()
    {
        var doc = await StagedPdfAsync("cancel-image.pdf", pages: 1);
        var live = (FakePdfHandle)doc.EngineHandle!;
        using var cts = new CancellationTokenSource();
        var redactor = new FakeRedactionService(_editor.Calls) { CancelAfterWrite = cts };

        var result = await Service(redactor).ExportAsync(new ExportJobSpec(doc, WellKnownFormatIds.Png, Path.Combine(_folder, "cancel.png")), null, cts.Token);

        Assert.Equal(ExportStatus.Cancelled, result.Status);
        var copyFile = Assert.Single(redactor.WrittenCopies);
        Assert.False(File.Exists(copyFile.OutputPath), "The redacted temporary copy must be deleted on cancellation.");
        Assert.Empty(_engine.Opened);
        Assert.Empty(Directory.GetFiles(_folder, "*.png"));
        Assert.Empty(live.Renders);
        AssertUntouched(doc, live, stagedCount: 1, overlayRedactions: 1);
    }

    [Fact]
    public async Task PdfToImage_ReturnsTheScrubbersWarnings()
    {
        var doc = await StagedPdfAsync("warn.pdf", pages: 1);
        var redactor = new FakeRedactionService(_editor.Calls) { Warnings = ["A shading crossing a redaction was painted over."] };

        var result = await Service(redactor).ExportAsync(new ExportJobSpec(doc, WellKnownFormatIds.Jpeg, Path.Combine(_folder, "warn.jpg")), null, default);

        Assert.Equal(ExportStatus.Succeeded, result.Status);
        Assert.True(result.HasRedactionWarnings);
        Assert.Equal(redactor.Warnings, result.RedactionReport!.Warnings);
        Assert.Contains("1 warning(s)", result.Message, StringComparison.Ordinal);
    }

    // ---- Batch ------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(WellKnownFormatIds.Pdf)]
    [InlineData(WellKnownFormatIds.Png)]
    public async Task Batch_AppliesTheRulePerDocument(string formatId)
    {
        var first = await StagedPdfAsync("first.pdf", pages: 1);
        var plain = TestDocs.Pdf(1, Path.Combine(_folder, "second.pdf"));
        var third = await StagedPdfAsync("third.pdf", pages: 1);
        var redactor = new FakeRedactionService(_editor.Calls);
        var outputFolder = Path.Combine(_folder, "batch");
        var spec = new BatchExportSpec([first, plain, third], formatId, outputFolder, new ExportJobSpec(first, formatId, string.Empty), FileNameConflictPolicy.AppendNumber);

        var result = await Service(redactor).ExportBatchAsync(spec, null, default);

        Assert.Equal(3, result.SucceededCount);
        Assert.Equal([true, false, true], result.Items.Select(i => i.RedactionReport is not null));
        Assert.Equal(2, result.Items.Count(i => i.RedactionReport is not null));
        Assert.Equal(new object?[] { first.EngineHandle, third.EngineHandle }, redactor.WrittenCopies.Select(c => (object?)c.Handle));
        Assert.Empty(redactor.AppliedInPlace);
        if (formatId == WellKnownFormatIds.Png)
        {
            // Only the document without staged redactions renders from its live handle.
            Assert.Empty(((FakePdfHandle)first.EngineHandle!).Renders);
            Assert.Single(((FakePdfHandle)plain.EngineHandle!).Renders);
            Assert.Empty(((FakePdfHandle)third.EngineHandle!).Renders);
            Assert.Equal(2, _engine.Opened.Count);
            Assert.All(_engine.OpenedHandles, h => Assert.True(h.IsDisposed));
        }
        else
        {
            Assert.Single(_editor.Calls, c => c == "save");
        }

        // Temporary files (atomic-write siblings or redacted copies) never survive.
        Assert.All(redactor.WrittenCopies, c => Assert.False(File.Exists(c.OutputPath)));
        Assert.Equal(3, Directory.GetFiles(outputFolder).Length);
        AssertUntouched(first, (FakePdfHandle)first.EngineHandle!, stagedCount: 1, overlayRedactions: 1);
        AssertUntouched(third, (FakePdfHandle)third.EngineHandle!, stagedCount: 1, overlayRedactions: 1);
    }

    [Fact]
    public async Task Batch_ThroughThePort_CarriesTheReports()
    {
        var doc = await StagedPdfAsync("one.pdf", pages: 1);
        var redactor = new FakeRedactionService(_editor.Calls);
        IExportService service = Service(redactor);

        var result = await service.ExportBatchAsync(new BatchExportSpec([doc], WellKnownFormatIds.Pdf, Path.Combine(_folder, "b"), new ExportJobSpec(doc, WellKnownFormatIds.Pdf, string.Empty), FileNameConflictPolicy.AppendNumber), null, default);

        Assert.Equal(1, result.SucceededCount);
        Assert.Single(redactor.WrittenCopies);
        Assert.Contains("applied permanently", result.Items[0].Message, StringComparison.Ordinal);
        Assert.NotNull(result.Items[0].RedactionReport);
        Assert.False(result.Items[0].HasRedactionWarnings);
    }

    // ---- Helpers ----------------------------------------------------------------------------------------------------

    private static void AssertUntouched(PreviewDocument doc, FakePdfHandle live, int stagedCount, int overlayRedactions)
    {
        Assert.Same(live, doc.EngineHandle);
        Assert.False(live.IsDisposed);
        Assert.Equal(stagedCount, ((PdfDocState)doc.Payload).StagedRedactions.Count);
        Assert.Equal(overlayRedactions, doc.Overlay.ToAnnotationRecords().Count(r => r.Kind == AnnotationKind.Redact));
        Assert.True(doc.IsDirty);
        Assert.True(doc.UndoStack.CanUndo);
        Assert.Equal(PersistenceMode.ExplicitSave, doc.PersistenceMode);
    }

    private static AnnotationRecord Redact(int page, RectD bounds)
        => new(Guid.NewGuid(), AnnotationKind.Redact, page, bounds, ColorRgba.Black, ColorRgba.Black, 0, null, null, null, null, null, null, false);

    /// <summary>A dirty PDF with a note on page 1, a staged overlay redaction on the last page and a staged payload redaction on page 1.</summary>
    private async Task<PreviewDocument> StagedPdfAsync(string name, int pages)
    {
        var path = Path.Combine(_folder, name);
        await File.WriteAllTextAsync(path, $"FAKEPDF:{pages}");
        var doc = TestDocs.Pdf(pages, path);
        var pdf = (PdfDocState)doc.Payload;
        doc.Overlay.LoadFrom([TestDocs.Note(0), Redact(pages - 1, new RectD(10, 20, 30, 40))]);
        pdf.StagedRedactions.Add(new RedactionRect(Guid.NewGuid(), pdf.PageOrder[0].Id, new RectD(1, 1, 5, 5)));
        await TestDocs.MakeDirtyAsync(doc);
        return doc;
    }

    private ExportService Service(IPdfRedactionService? redaction, IPdfSecurityService? security = null)
        => new(_codecs, _engine, _editor, _factory, security, redaction: redaction);
}
