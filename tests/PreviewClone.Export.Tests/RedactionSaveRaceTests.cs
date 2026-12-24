using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Export;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Overlay;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Commands;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Engine;
using PreviewClone.Pdf.Syntax;

namespace PreviewClone.Export.Tests;

/// <summary>
/// A save that applies redactions takes a while and then replaces the open document with the written file. Whatever the user
/// does to the document in the meantime must not be lost, and must not lead the redaction to another page. With the real PDF
/// engine.
/// </summary>
public sealed class RedactionSaveRaceTests : IAsyncDisposable
{
    private const string Secret = "SECRET-4111-2222";

    private readonly string _folder = TestDocs.NewFolder();
    private readonly ServiceProvider _services = new ServiceCollection()
        .AddSingleton<IOverlaySceneGraphFactory, InMemoryOverlayFactory>()
        .AddPreviewClonePdf()
        .BuildServiceProvider();

    private readonly List<PreviewDocument> _opened = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IPdfEngine Engine => _services.GetRequiredService<IPdfEngine>();

    private IPdfStructureEditor Editor => _services.GetRequiredService<IPdfStructureEditor>();

    public async ValueTask DisposeAsync()
    {
        foreach (var document in _opened)
        {
            await document.DisposeAsync();
        }

        await _services.DisposeAsync();
        Directory.Delete(_folder, recursive: true);
    }

    [Theory]
    [InlineData("after the copy was taken")]
    [InlineData("while the written file is opened")]
    [InlineData("still running when the file is written")]
    public async Task AnEditDuringTheSave_IsKept_AndTheNextSaveWritesIt(string moment)
    {
        var document = await OpenAsync();
        var redactor = new HookedRedactor(_services.GetRequiredService<IPdfRedactionService>());
        var engine = new HookedEngine(Engine);
        var running = Task.CompletedTask;
        switch (moment)
        {
            case "after the copy was taken":
                redactor.After = () => document.UndoStack.ExecuteAsync(new RotateCommand(document, Editor, 1, TimeSpan.Zero), Ct);
                break;
            case "while the written file is opened":
                engine.AfterOpen = () => document.UndoStack.ExecuteAsync(new RotateCommand(document, Editor, 1, TimeSpan.Zero), Ct);
                break;
            default:
                redactor.After = () =>
                {
                    running = document.UndoStack.ExecuteAsync(new RotateCommand(document, Editor, 1, TimeSpan.FromMilliseconds(300)), Ct);
                    return Task.CompletedTask;
                };
                break;
        }

        var service = Service(engine, redactor);
        var handle = document.EngineHandle;

        var result = await service.SaveDocumentAsync(document, Ct);
        await running;

        // The file is redacted; the document keeps everything, and says that it has something to save.
        Assert.False(PdfRawInspector.ContainsText(await File.ReadAllBytesAsync(document.FilePath!, Ct), Secret));
        Assert.True(result.RedactionsApplied);
        Assert.False(result.Reloaded);
        Assert.False(result.RequiresReload);
        Assert.Contains("while it was being saved", result.Note, StringComparison.Ordinal);
        Assert.Same(handle, document.EngineHandle);
        Assert.True(document.IsDirty);
        Assert.True(document.UndoStack.CanUndo);
        Assert.Single(((PdfDocState)document.Payload).StagedRedactions);
        Assert.Equal(1, await RotationAsync((IPdfDocumentHandle)document.EngineHandle!));

        redactor.After = null;
        engine.AfterOpen = null;
        result = await service.SaveDocumentAsync(document, Ct);

        Assert.True(result.Reloaded);
        Assert.Null(result.Note);
        Assert.False(document.IsDirty);
        Assert.Empty(((PdfDocState)document.Payload).StagedRedactions);
        Assert.False(PdfRawInspector.ContainsText(await File.ReadAllBytesAsync(document.FilePath!, Ct), Secret));
        Assert.Equal(1, await RotationAsync((IPdfDocumentHandle)document.EngineHandle!));
    }

    [Fact]
    public async Task AnEditBehindTheReload_BelongsToTheReloadedDocument()
    {
        // The old document is closed last; the user may already work with the new one then.
        var document = await OpenAsync();
        var old = new HookedHandle((IPdfDocumentHandle)document.EngineHandle!);
        document.EngineHandle = old;
        old.BeforeDispose = () => document.UndoStack.ExecuteAsync(new RotateCommand(document, Editor, 1, TimeSpan.Zero), Ct);

        var result = await Service(new HookedEngine(Engine), new HookedRedactor(_services.GetRequiredService<IPdfRedactionService>())).SaveDocumentAsync(document, Ct);

        Assert.True(result.Reloaded);
        Assert.True(document.IsDirty);
        Assert.True(document.UndoStack.CanUndo);
        Assert.Equal(1, await RotationAsync((IPdfDocumentHandle)document.EngineHandle!));
    }

    [Theory]
    [InlineData("save", false)]
    [InlineData("save", true)]
    [InlineData(WellKnownFormatIds.Pdf, false)]
    [InlineData(WellKnownFormatIds.Pdf, true)]
    [InlineData(WellKnownFormatIds.Png, false)]
    [InlineData(WellKnownFormatIds.Png, true)]
    public async Task PagesThatMoveBeforeTheCopyIsTaken_DoNotLeadTheRedactionToAnotherPage(string target, bool isRecordedLate)
    {
        var document = await OpenAsync();
        var original = await File.ReadAllBytesAsync(document.FilePath!, Ct);
        var redactor = new HookedRedactor(_services.GetRequiredService<IPdfRedactionService>())
        {
            Before = async () =>
            {
                // The pages move in the engine first; the document knows it when the command ends.
                var swap = new SwapPagesCommand(document, Editor, TimeSpan.FromMilliseconds(isRecordedLate ? 700 : 0));
                var running = document.UndoStack.ExecuteAsync(swap, Ct);
                await (isRecordedLate ? swap.Moved : running);
            },
        };
        var output = Path.Combine(_folder, "export." + target);

        if (target != "save")
        {
            var service = new ExportService(new FakeCodecRegistry(TestDocs.Png), Engine, Editor, _services.GetRequiredService<IPdfDocumentFactory>(), pdfSecurity: null, redaction: redactor);
            var result = await service.ExportAsync(new ExportJobSpec(document, target, output), null, Ct);
            Assert.False(result.Succeeded);
            Assert.Contains("pages", result.Message, StringComparison.Ordinal);
            Assert.Empty(Directory.GetFiles(_folder, "export*"));
        }
        else
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Service(new HookedEngine(Engine), redactor).SaveDocumentAsync(document, Ct));
            Assert.Contains("pages", error.Message, StringComparison.Ordinal);
            Assert.Equal(original, await File.ReadAllBytesAsync(document.FilePath!, Ct));
        }

        Assert.True(document.IsDirty);
        Assert.Single(((PdfDocState)document.Payload).StagedRedactions);

        // The next save finds the pages where they are now.
        redactor.Before = null;
        await Service(new HookedEngine(Engine), redactor).SaveDocumentAsync(document, Ct);
        var written = await File.ReadAllBytesAsync(document.FilePath!, Ct);
        Assert.False(PdfRawInspector.ContainsText(written, Secret));
        Assert.True(PdfRawInspector.ContainsText(written, "Second page"));
    }

    // ------------------------------------------------------------------ helpers

    private static async Task<int> RotationAsync(IPdfDocumentHandle handle)
    {
        return (await handle.GetPageGeometryAsync(0, Ct)).Rotation == PageRotation.Rotate90 ? 1 : 0;
    }

    private DocumentPersistenceService Service(IPdfEngine engine, IPdfRedactionService redactor) => new(pdfEngine: engine, pdfEditor: Editor, redaction: redactor);

    private async Task<PreviewDocument> OpenAsync()
    {
        if (!_services.GetRequiredService<PdfiumWorker>().IsAvailable)
        {
            Assert.Skip("PDFium is not available on this machine: " + _services.GetRequiredService<PdfiumWorker>().UnavailableReason);
        }

        var path = Path.Combine(_folder, "source.pdf");
        await File.WriteAllBytesAsync(path, BuildPdf(), Ct);
        var document = await Engine.OpenAsync(new FileDocumentSource(path), DocumentOpenOptions.Default, Ct);
        _opened.Add(document);
        var pdf = (PdfDocState)document.Payload;
        pdf.StagedRedactions.Add(new RedactionRect(Guid.NewGuid(), pdf.PageOrder[0].Id, new RectD(70, 690, 400, 30)));
        await document.UndoStack.ExecuteAsync(new NothingCommand(), Ct);
        return document;
    }

    private static byte[] BuildPdf()
    {
        string[] pages = [$"BT /F1 14 Tf 72 700 Td ({Secret}) Tj ET", "BT /F1 14 Tf 72 700 Td (Second page) Tj ET"];
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [4 0 R 6 0 R] /Count 2 >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
        };
        foreach (var page in pages)
        {
            objects.Add(string.Create(CultureInfo.InvariantCulture, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 3 0 R >> >> /Contents {objects.Count + 2} 0 R >>"));
            objects.Add(string.Create(CultureInfo.InvariantCulture, $"<< /Length {page.Length} >>\nstream\n{page}\nendstream"));
        }

        var file = new System.Text.StringBuilder("%PDF-1.7\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Count; i++)
        {
            offsets.Add(file.Length);
            file.Append(CultureInfo.InvariantCulture, $"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }

        var start = file.Length;
        file.Append(CultureInfo.InvariantCulture, $"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        offsets.ForEach(o => file.Append(CultureInfo.InvariantCulture, $"{o:D10} 00000 n \n"));
        file.Append(CultureInfo.InvariantCulture, $"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{start}\n%%EOF\n");
        return System.Text.Encoding.ASCII.GetBytes(file.ToString());
    }

    /// <summary>An edit from before the save.</summary>
    private sealed class NothingCommand() : DocumentCommand("Nothing", CommandCategory.Structural)
    {
        public override ValueTask ExecuteAsync(CancellationToken ct) => ValueTask.CompletedTask;

        public override ValueTask UndoAsync(CancellationToken ct) => ValueTask.CompletedTask;
    }

    private sealed class RotateCommand(PreviewDocument document, IPdfStructureEditor editor, int turns, TimeSpan delay) : DocumentCommand("Rotate", CommandCategory.Structural)
    {
        public override async ValueTask ExecuteAsync(CancellationToken ct)
        {
            await Task.Delay(delay, ct);
            await editor.RotatePagesAsync(Unwrap(document), [0], turns, ct);
        }

        public override async ValueTask UndoAsync(CancellationToken ct) => await editor.RotatePagesAsync(Unwrap(document), [0], -turns, ct);
    }

    private sealed class SwapPagesCommand(PreviewDocument document, IPdfStructureEditor editor, TimeSpan delay) : DocumentCommand("Move Page", CommandCategory.Structural)
    {
        private readonly TaskCompletionSource _moved = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Gets a task that ends when the engine has moved the pages.</summary>
        public Task Moved => _moved.Task;

        public override async ValueTask ExecuteAsync(CancellationToken ct)
        {
            await editor.ReorderPagesAsync(Unwrap(document), [1, 0], ct);
            _moved.TrySetResult();
            await Task.Delay(delay, ct);
            ((PdfDocState)document.Payload).PageOrder.Move(0, 1);
        }

        public override ValueTask UndoAsync(CancellationToken ct) => ExecuteAsync(ct);
    }

    private static IPdfDocumentHandle Unwrap(PreviewDocument document)
        => document.EngineHandle is HookedHandle hooked ? hooked.Inner : (IPdfDocumentHandle)document.EngineHandle!;

    /// <summary>Lets something happen around the redaction.</summary>
    private sealed class HookedRedactor(IPdfRedactionService inner) : IPdfRedactionService
    {
        public Func<Task>? Before { get; set; }

        public Func<Task>? After { get; set; }

        public Task<RedactionReport> ApplyAsync(IPdfDocumentHandle handle, IReadOnlyList<RedactionRect> redactions, RedactionOptions options, CancellationToken ct = default)
            => inner.ApplyAsync(handle, redactions, options, ct);

        public async Task<RedactionReport> RedactToFileAsync(IPdfDocumentHandle handle, IReadOnlyList<RedactionRect> redactions, RedactionOptions options, string outputPath, CancellationToken ct = default)
        {
            await (Before?.Invoke() ?? Task.CompletedTask);
            var report = await inner.RedactToFileAsync(handle, redactions, options, outputPath, ct);
            await (After?.Invoke() ?? Task.CompletedTask);
            return report;
        }
    }

    /// <summary>Lets something happen after a file was opened.</summary>
    private sealed class HookedEngine(IPdfEngine inner) : IPdfEngine
    {
        public Func<Task>? AfterOpen { get; set; }

        public DocumentKind Kind => inner.Kind;

        public IPdfDocumentHandle GetHandle(PreviewDocument doc) => Unwrap(doc);

        public IReadOnlyCollection<string> SupportedExtensions => inner.SupportedExtensions;

        public bool CanOpen(string extension, ReadOnlySpan<byte> header) => inner.CanOpen(extension, header);

        public async Task<PreviewDocument> OpenAsync(DocumentSource source, DocumentOpenOptions options, CancellationToken ct)
        {
            var document = await inner.OpenAsync(source, options, ct);
            await (AfterOpen?.Invoke() ?? Task.CompletedTask);
            return document;
        }
    }

    /// <summary>Lets something happen before an engine handle is closed.</summary>
    private sealed class HookedHandle(IPdfDocumentHandle inner) : IAsyncDisposable
    {
        public IPdfDocumentHandle Inner => inner;

        public Func<Task>? BeforeDispose { get; set; }

        public async ValueTask DisposeAsync()
        {
            await (BeforeDispose?.Invoke() ?? Task.CompletedTask);
            await inner.DisposeAsync();
        }
    }

    private sealed class InMemoryOverlayFactory : IOverlaySceneGraphFactory
    {
        public IOverlaySceneGraph Create(DocumentKind kind) => new InMemoryOverlaySceneGraph();
    }
}
