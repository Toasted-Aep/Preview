using Microsoft.Extensions.DependencyInjection;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Export;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Overlay;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Engine;
using PreviewClone.Pdf.Security;
using PreviewClone.Pdf.Syntax;
using PreviewClone.Pdf.Tests.TestSupport;

namespace PreviewClone.Export.Tests;

/// <summary>
/// Saving and exporting a redacted, password-protected PDF end to end with the real PDF engine: the output keeps the
/// protection (or gets the newly chosen one), does not contain the removed text after an independent QPDF decryption, and
/// no intermediate file is ever written in clear text.
/// </summary>
public sealed class EncryptedPdfExportTests : IAsyncDisposable
{
    private const string User = "open-pw";
    private const string Owner = "owner-pw";

    private readonly string _folder = TestDocs.NewFolder();
    private readonly ServiceProvider _services = new ServiceCollection()
        .AddSingleton<IOverlaySceneGraphFactory, InMemoryOverlayFactory>()
        .AddPreviewClonePdf()
        .BuildServiceProvider();

    private readonly FakeCodecRegistry _codecs = new(TestDocs.Png);
    private readonly List<PreviewDocument> _opened = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        foreach (var document in _opened)
        {
            await document.DisposeAsync();
        }

        await _services.DisposeAsync();
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    public static TheoryData<string> Profiles() => ["RC4-128 V2 R3", "AES-128 V4 R4", "AES-256 V5 R6"];

    [Theory]
    [MemberData(nameof(Profiles))]
    public async Task Save_AppliesTheRedaction_KeepsBothPasswords_AndReportsItAsVerified(string profile)
    {
        var (doc, path, original) = await OpenStagedAsync(profile);
        await TestDocs.MakeDirtyAsync(doc);
        var engine = _services.GetRequiredService<IPdfEngine>();
        var service = new DocumentPersistenceService(_codecs, engine, _services.GetRequiredService<IPdfStructureEditor>(), [(IDocumentEngine)engine], redaction: Redactor());

        var result = await service.SaveDocumentAsync(doc, Ct);

        Assert.True(result.Written && result.Reloaded);
        AssertVerified(result.RedactionReport);
        await AssertProtectedAndCleanAsync(original, path, pages: 2);
        Assert.DoesNotContain("Quillfeather", await engine.GetHandle(doc).GetPageTextAsync(0, Ct), StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Profiles))]
    public async Task Export_OfTheWholeDocument_AndOfOnePage_KeepsTheProtection(string profile)
    {
        var (doc, path, original) = await OpenStagedAsync(profile);
        foreach (var pages in new int[]?[] { null, [0] })
        {
            var output = Path.Combine(_folder, $"export-{pages?.Length ?? 0}.pdf");

            var result = await Exporter().ExportAsync(new ExportJobSpec(doc, WellKnownFormatIds.Pdf, output, PageIndices: pages), null, Ct);

            Assert.True(result.Succeeded, result.Message ?? result.Error?.ToString());
            AssertVerified(result.RedactionReport);
            await AssertProtectedAndCleanAsync(original, output, pages?.Length ?? 2);
        }

        // The open document and its file still hold the text.
        Assert.Equal(original, await File.ReadAllBytesAsync(path, Ct));
        Assert.Contains(SecretPdfs.Secret, await _services.GetRequiredService<IPdfEngine>().GetHandle(doc).GetPageTextAsync(0, Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Export_WithNewPasswords_ReplacesTheOldOnes()
    {
        var security = _services.GetRequiredService<IPdfSecurityService>();
        if (!security.IsAvailable)
        {
            Assert.Skip("QPDF is not installed in native/qpdf/<rid> (run scripts/Fetch-Qpdf.ps1).");
        }

        var (doc, _, _) = await OpenStagedAsync("AES-128 V4 R4");
        foreach (var pages in new int[]?[] { null, [0] })
        {
            var output = Path.Combine(_folder, $"new-{pages?.Length ?? 0}.pdf");

            var result = await Exporter().ExportAsync(
                new ExportJobSpec(doc, WellKnownFormatIds.Pdf, output, PageIndices: pages, Encryption: new PdfEncryptionOptions("fresh-1", "fresh-2", PdfPermissions.All)), null, Ct);

            Assert.True(result.Succeeded, result.Message ?? result.Error?.ToString());
            var bytes = await File.ReadAllBytesAsync(output, Ct);
            Assert.Empty(SecretPdfs.FindLeaks(QpdfCheck.Decrypt(bytes, "fresh-1").Plain));
            var engine = _services.GetRequiredService<IPdfEngine>();
            await Assert.ThrowsAsync<PasswordRequiredException>(() => engine.OpenAsync(new FileDocumentSource(output), new DocumentOpenOptions(User), Ct));
        }
    }

    [Fact]
    public async Task Export_ToAnImage_ShowsTheRedactedPage()
    {
        var (doc, _, _) = await OpenStagedAsync("AES-256 V5 R6");

        var result = await Exporter().ExportAsync(new ExportJobSpec(doc, WellKnownFormatIds.Png, Path.Combine(_folder, "page.png"), PageIndices: [0]), null, Ct);

        Assert.True(result.Succeeded, result.Message ?? result.Error?.ToString());
        AssertVerified(result.RedactionReport);
        Assert.Single(_codecs.Encodes);
    }

    // ------------------------------------------------------------------ helpers

    private static void AssertVerified(RedactionReport? report)
    {
        Assert.NotNull(report);
        Assert.True(report.Verified && report.Warnings.Count == 0, string.Join(" | ", report.Warnings));
        Assert.True(report.GlyphsRemoved >= SecretPdfs.Secret.Replace(" ", string.Empty, StringComparison.Ordinal).Length);
    }

    private async Task AssertProtectedAndCleanAsync(byte[] original, string path, int pages)
    {
        var written = await File.ReadAllBytesAsync(path, Ct);
        Assert.Empty(SecretPdfs.FindLeaksInRawBytes(written));
        var engine = _services.GetRequiredService<IPdfEngine>();
        await Assert.ThrowsAsync<PasswordRequiredException>(() => engine.OpenAsync(new FileDocumentSource(path), DocumentOpenOptions.Default, Ct));
        foreach (var password in new[] { User, Owner })
        {
            var before = QpdfCheck.Decrypt(original, password);
            var after = QpdfCheck.Decrypt(written, password);
            Assert.Empty(after.Problems);
            Assert.Empty(SecretPdfs.FindLeaks(after.Plain));
            Assert.Equal((before.AllowExtract, before.AllowModify, before.AllowPrintHigh), (after.AllowExtract, after.AllowModify, after.AllowPrintHigh));
            var reopened = await engine.OpenAsync(new FileDocumentSource(path), new DocumentOpenOptions(password), Ct);
            _opened.Add(reopened);
            var handle = engine.GetHandle(reopened);
            Assert.Equal(pages, handle.PageCount);
            Assert.Contains(SecretPdfs.Survivor, await handle.GetPageTextAsync(0, Ct), StringComparison.Ordinal);
        }
    }

    private ExportService Exporter()
        => new(
            _codecs,
            _services.GetRequiredService<IPdfEngine>(),
            new ProtectedFilesOnlyEditor(_services.GetRequiredService<IPdfStructureEditor>()),
            _services.GetRequiredService<IPdfDocumentFactory>(),
            _services.GetRequiredService<IPdfSecurityService>(),
            redaction: Redactor());

    private ProtectedFilesOnlyRedactor Redactor() => new(_services.GetRequiredService<IPdfRedactionService>());

    private async Task<(PreviewDocument Document, string Path, byte[] Original)> OpenStagedAsync(string profile)
    {
        if (!_services.GetRequiredService<PdfiumWorker>().IsAvailable)
        {
            Assert.Skip("PDFium is not available on this machine: " + _services.GetRequiredService<PdfiumWorker>().UnavailableReason);
        }

        var bytes = EncryptedPdfFactory.Encrypt(SecretPdfs.Create(), EncryptionProfile.Find(profile), User, Owner, objectStreams: true);
        var path = Path.Combine(_folder, "locked.pdf");
        await File.WriteAllBytesAsync(path, bytes, Ct);
        var engine = _services.GetRequiredService<IPdfEngine>();
        var doc = await engine.OpenAsync(new FileDocumentSource(path), new DocumentOpenOptions(User), Ct);
        _opened.Add(doc);
        var handle = engine.GetHandle(doc);
        var pdf = (PdfDocState)doc.Payload;
        var hit = Assert.Single(await handle.SearchAsync(SecretPdfs.Secret, new PdfSearchOptions(MatchCase: true, PageIndices: [0]), Ct));
        var box = RectD.BoundingBox(hit.Quads.SelectMany(q => new[] { q.TopLeft, q.BottomRight }));
        pdf.StagedRedactions.Add(new RedactionRect(Guid.NewGuid(), pdf.PageOrder[0].Id, new RectD(box.X - 2, box.Y - 2, box.Width + 4, box.Height + 4)));
        return (doc, path, bytes);
    }

    /// <summary>Fails when a file written for an encrypted document is readable without a password.</summary>
    private static void AssertProtected(string path)
    {
        var bytes = File.ReadAllBytes(path);
        Assert.True(PdfFileReader.Open(bytes, User).Protection is not null, "An intermediate file was written without encryption: " + path);
        Assert.Empty(SecretPdfs.FindLeaksInRawBytes(bytes));
    }

    private sealed class ProtectedFilesOnlyRedactor(IPdfRedactionService inner) : IPdfRedactionService
    {
        public Task<RedactionReport> ApplyAsync(IPdfDocumentHandle handle, IReadOnlyList<RedactionRect> redactions, RedactionOptions options, CancellationToken ct = default)
            => inner.ApplyAsync(handle, redactions, options, ct);

        public async Task<RedactionReport> RedactToFileAsync(IPdfDocumentHandle handle, IReadOnlyList<RedactionRect> redactions, RedactionOptions options, string outputPath, CancellationToken ct = default)
        {
            var report = await inner.RedactToFileAsync(handle, redactions, options, outputPath, ct);
            AssertProtected(outputPath);
            return report;
        }
    }

    private sealed class ProtectedFilesOnlyEditor(IPdfStructureEditor inner) : IPdfStructureEditor
    {
        public Task ReorderPagesAsync(IPdfDocumentHandle handle, IReadOnlyList<int> newOrder, CancellationToken ct = default) => inner.ReorderPagesAsync(handle, newOrder, ct);

        public Task DeletePagesAsync(IPdfDocumentHandle handle, IReadOnlyList<int> pages, CancellationToken ct = default) => inner.DeletePagesAsync(handle, pages, ct);

        public Task InsertBlankPageAsync(IPdfDocumentHandle handle, int index, SizeD sizePoints, CancellationToken ct = default) => inner.InsertBlankPageAsync(handle, index, sizePoints, ct);

        public Task<int> InsertPagesFromFileAsync(IPdfDocumentHandle handle, int index, string path, IReadOnlyList<int>? pages, string? password, CancellationToken ct = default) => inner.InsertPagesFromFileAsync(handle, index, path, pages, password, ct);

        public Task RotatePagesAsync(IPdfDocumentHandle handle, IReadOnlyList<int> pages, int quarterTurnsClockwise, CancellationToken ct = default) => inner.RotatePagesAsync(handle, pages, quarterTurnsClockwise, ct);

        public Task SetCropBoxAsync(IPdfDocumentHandle handle, IReadOnlyList<int> pages, RectD? cropBoxPoints, CancellationToken ct = default) => inner.SetCropBoxAsync(handle, pages, cropBoxPoints, ct);

        public Task WriteAnnotationsAsync(IPdfDocumentHandle handle, int page, IReadOnlyList<AnnotationRecord> annotations, CancellationToken ct = default) => inner.WriteAnnotationsAsync(handle, page, annotations, ct);

        public async Task ExtractPagesAsync(IPdfDocumentHandle handle, IReadOnlyList<int> pages, string outputPath, CancellationToken ct = default)
        {
            await inner.ExtractPagesAsync(handle, pages, outputPath, ct);
            AssertProtected(outputPath);
        }

        public async Task SaveAsync(IPdfDocumentHandle handle, string outputPath, PdfSaveOptions options, CancellationToken ct = default)
        {
            await inner.SaveAsync(handle, outputPath, options, ct);
            AssertProtected(outputPath);
        }
    }

    private sealed class InMemoryOverlayFactory : IOverlaySceneGraphFactory
    {
        public IOverlaySceneGraph Create(DocumentKind kind) => new InMemoryOverlaySceneGraph();
    }
}
