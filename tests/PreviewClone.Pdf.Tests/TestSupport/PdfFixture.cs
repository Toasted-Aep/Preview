using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Overlay;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Editing;
using PreviewClone.Pdf.Engine;
using PreviewClone.Pdf.Security;

[assembly: AssemblyFixture(typeof(PreviewClone.Pdf.Tests.TestSupport.PdfFixture))]

namespace PreviewClone.Pdf.Tests.TestSupport;

/// <summary>Overlay factory stand-in (the Overlay layer is not referenced by the PDF tests).</summary>
internal sealed class FakeOverlayFactory : IOverlaySceneGraphFactory
{
    public IOverlaySceneGraph Create(DocumentKind kind) => new InMemoryOverlaySceneGraph();
}

/// <summary>
/// Assembly-wide fixture: one PDFium worker, engine, editor and factory, plus a private temp folder for generated files.
/// QPDF is pointed at an empty folder so the "QPDF unavailable" behaviour is deterministic on every machine.
/// </summary>
public sealed class PdfFixture : IAsyncDisposable
{
    private readonly List<PreviewDocument> _documents = [];
    private readonly Lock _gate = new();

    public PdfFixture()
    {
        TempDirectory = Path.Combine(Path.GetTempPath(), "PreviewClone.Pdf.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(TempDirectory);
        EmptyQpdfDirectory = Directory.CreateDirectory(Path.Combine(TempDirectory, "no-qpdf")).FullName;
        Worker = new PdfiumWorker();
        Security = new QpdfSecurityService([EmptyQpdfDirectory]);
        Engine = new PdfiumEngine(Worker, new FakeOverlayFactory(), Security);
        Editor = new PdfiumStructureEditor(Security);
        Factory = new PdfiumDocumentFactory(Worker);
    }

    public string TempDirectory { get; }

    public string EmptyQpdfDirectory { get; }

    internal PdfiumWorker Worker { get; }

    internal QpdfSecurityService Security { get; }

    internal PdfiumEngine Engine { get; }

    internal PdfiumStructureEditor Editor { get; }

    internal PdfiumDocumentFactory Factory { get; }

    /// <summary>Skips the calling test when pdfium.dll could not be loaded on this machine.</summary>
    public void RequirePdfium()
    {
        if (!Worker.IsAvailable)
        {
            Assert.Skip("PDFium is not available on this machine: " + Worker.UnavailableReason);
        }
    }

    public string NewPath(string name = "doc.pdf")
    {
        var folder = Path.Combine(TempDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return Path.Combine(folder, name);
    }

    public string WriteTemp(byte[] bytes, string name = "doc.pdf")
    {
        var path = NewPath(name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    public async Task<PreviewDocument> OpenAsync(string path, string? password = null)
    {
        RequirePdfium();
        var document = await Engine.OpenAsync(new FileDocumentSource(path), new DocumentOpenOptions(password), TestContext.Current.CancellationToken);
        lock (_gate)
        {
            _documents.Add(document);
        }

        return document;
    }

    public Task<PreviewDocument> OpenAsync(byte[] bytes) => OpenAsync(WriteTemp(bytes));

    public async Task<PreviewDocument> OpenStandardAsync()
    {
        RequirePdfium();
        return await OpenAsync(await TestPdfFactory.CreateAsync(Worker, TestPdfFactory.StandardPages));
    }

    public PdfiumDocumentHandle Handle(PreviewDocument document) => (PdfiumDocumentHandle)Engine.GetHandle(document);

    /// <summary>Saves the document to a new file, reopens it and returns what is observable on every page.</summary>
    public async Task<IReadOnlyList<PageSnapshot>> SaveAndSnapshotAsync(PreviewDocument document)
    {
        var path = NewPath("saved.pdf");
        await Editor.SaveAsync(Handle(document), path, PdfSaveOptions.Default, TestContext.Current.CancellationToken);
        var reopened = await OpenAsync(path);
        return await SnapshotAsync(reopened);
    }

    public async Task<IReadOnlyList<PageSnapshot>> SnapshotAsync(PreviewDocument document)
    {
        var handle = Handle(document);
        var pages = new List<PageSnapshot>(handle.PageCount);
        for (var i = 0; i < handle.PageCount; i++)
        {
            var geometry = await handle.GetPageGeometryAsync(i, TestContext.Current.CancellationToken);
            var text = await handle.GetPageTextAsync(i, TestContext.Current.CancellationToken);
            pages.Add(new PageSnapshot(geometry.MediaBox.Width, geometry.MediaBox.Height, geometry.Rotation.ToDegrees(), geometry.CropBox, text.Trim()));
        }

        return pages;
    }

    public async ValueTask DisposeAsync()
    {
        PreviewDocument[] documents;
        lock (_gate)
        {
            documents = [.. _documents];
            _documents.Clear();
        }

        foreach (var document in documents)
        {
            await document.DisposeAsync();
        }

        await Worker.DisposeAsync();
        try
        {
            Directory.Delete(TempDirectory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort: a virus scanner may still hold a generated file.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>What a reopened page looks like: unrotated MediaBox size, /Rotate degrees, CropBox and extracted text.</summary>
public sealed record PageSnapshot(double Width, double Height, int RotationDegrees, RectD? CropBox, string Text);
