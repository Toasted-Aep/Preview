using Microsoft.Extensions.DependencyInjection;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Overlay;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Commands;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Editing;
using PreviewClone.Pdf.Engine;
using PreviewClone.Pdf.Security;
using PreviewClone.Pdf.Tests.TestSupport;

namespace PreviewClone.Pdf.Tests;

public sealed class EditorSaveAndFactoryTests(PdfFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AnnotationRecord Record(AnnotationKind kind, RectD bounds, ColorRgba stroke, string? contents = null, string? author = null,
        IReadOnlyList<IReadOnlyList<PointD>>? ink = null, IReadOnlyList<PointD>? vertices = null, IReadOnlyList<RectD>? quads = null, ColorRgba? fill = null)
        => new(Guid.NewGuid(), kind, 0, bounds, stroke, fill, 2, contents, author, null, ink, vertices, quads, false);

    [Fact]
    public async Task ExtractPages_WritesANewFileInTheRequestedOrder()
    {
        var document = await fixture.OpenStandardAsync();
        var output = fixture.NewPath("extract.pdf");

        await fixture.Editor.ExtractPagesAsync(fixture.Engine.GetHandle(document), [2, 0], output, Ct);

        var pages = await fixture.SnapshotAsync(await fixture.OpenAsync(output));
        Assert.Equal(["hello again", "Hello World from PDFium"], pages.Select(p => p.Text));
        Assert.Equal(3, fixture.Engine.GetHandle(document).PageCount);
    }

    [Fact]
    public async Task Save_OverTheOpenFile_ReplacesItAtomically()
    {
        var document = await fixture.OpenStandardAsync();
        var path = document.FilePath!;
        var handle = fixture.Engine.GetHandle(document);
        await fixture.Editor.RotatePagesAsync(handle, [1], 2, Ct);

        await fixture.Editor.SaveAsync(handle, path, PdfSaveOptions.Default, Ct);
        await fixture.Editor.SaveAsync(handle, path, new PdfSaveOptions(Incremental: true), Ct);

        Assert.Equal([Path.GetFileName(path)], Directory.GetFiles(Path.GetDirectoryName(path)!).Select(Path.GetFileName));
        var pages = await fixture.SnapshotAsync(await fixture.OpenAsync(path));
        Assert.Equal([0, 180, 0], pages.Select(p => p.RotationDegrees));
        Assert.Equal("hello again", (await handle.GetPageTextAsync(2, Ct)).Trim());
    }

    [Fact]
    public async Task WriteAnnotations_RoundTripEveryMarkupKind()
    {
        var document = await fixture.OpenStandardAsync();
        var handle = fixture.Engine.GetHandle(document);
        var red = new ColorRgba(255, 0, 0, 255);
        var records = new List<AnnotationRecord>
        {
            Record(AnnotationKind.Highlight, new RectD(72, 690, 150, 30), ColorRgba.HighlightYellow, quads: [new RectD(72, 690, 60, 30), new RectD(140, 690, 80, 30)]),
            Record(AnnotationKind.Underline, new RectD(72, 650, 100, 20), red, quads: [new RectD(72, 650, 100, 20)]),
            Record(AnnotationKind.StrikeOut, new RectD(72, 620, 100, 20), red, quads: [new RectD(72, 620, 100, 20)]),
            Record(AnnotationKind.Ink, new RectD(300, 500, 100, 100), red, ink: [[new(300, 500), new(350, 560), new(400, 520)], [new(310, 590), new(390, 590)]]),
            Record(AnnotationKind.Square, new RectD(100, 300, 120, 80), red, fill: new ColorRgba(0, 0, 255, 255)),
            Record(AnnotationKind.Circle, new RectD(250, 300, 80, 80), red),
            Record(AnnotationKind.Line, new RectD(100, 200, 200, 50), red, vertices: [new(100, 200), new(300, 250)]),
            Record(AnnotationKind.Polygon, new RectD(350, 150, 100, 100), red, vertices: [new(350, 150), new(450, 150), new(400, 250)]),
            Record(AnnotationKind.FreeText, new RectD(100, 100, 200, 40), red, contents: "Free text body"),
            Record(AnnotationKind.Note, new RectD(500, 700, 24, 24), ColorRgba.HighlightYellow, contents: "A sticky note", author: "Reviewer"),
        };

        await fixture.Editor.WriteAnnotationsAsync(handle, 0, records, Ct);

        var path = fixture.NewPath("annotated.pdf");
        await fixture.Editor.SaveAsync(handle, path, PdfSaveOptions.Default, Ct);
        var reopened = await fixture.OpenAsync(path);
        var read = await fixture.Engine.GetHandle(reopened).GetAnnotationsAsync(0, Ct);
        Assert.Equal(records.Select(r => r.Kind).Order(), read.Select(r => r.Kind).Order());
        var note = Assert.Single(read, r => r.Kind == AnnotationKind.Note);
        Assert.Equal(("A sticky note", "Reviewer"), (note.Contents, note.Author));
        Assert.Equal(2, Assert.Single(read, r => r.Kind == AnnotationKind.Highlight).QuadRects?.Count);
        Assert.Equal(2, Assert.Single(read, r => r.Kind == AnnotationKind.Ink).InkPaths?.Count);
        Assert.Equal(3, Assert.Single(read, r => r.Kind == AnnotationKind.Polygon).Vertices?.Count);
        Assert.Equal("Free text body", Assert.Single(read, r => r.Kind == AnnotationKind.FreeText).Contents);
        var square = Assert.Single(read, r => r.Kind == AnnotationKind.Square);
        Assert.Equal((255, 0, 0), (square.Stroke.R, square.Stroke.G, square.Stroke.B));
        Assert.True(square.Bounds.Contains(new PointD(160, 340)));
        Assert.All(read, r => Assert.Equal(0, r.PageIndex));
        Assert.Equal(records.Count, ((InMemoryOverlaySceneGraph)reopened.Overlay).Count);

        // Writing again replaces the markup instead of duplicating it.
        await fixture.Editor.WriteAnnotationsAsync(handle, 0, records.Take(2).ToArray(), Ct);
        Assert.Equal(2, (await handle.GetAnnotationsAsync(0, Ct)).Count);
    }

    [Fact]
    public async Task Save_FlattenAnnotations_BakesMarkupIntoContentAndKeepsTheLiveDocument()
    {
        var document = await fixture.OpenStandardAsync();
        var handle = fixture.Engine.GetHandle(document);
        await fixture.Editor.WriteAnnotationsAsync(handle, 0, [Record(AnnotationKind.Square, new RectD(100, 100, 200, 200), new ColorRgba(0, 0, 0, 255), fill: new ColorRgba(0, 0, 0, 255))], Ct);
        var path = fixture.NewPath("flat.pdf");

        await fixture.Editor.SaveAsync(handle, path, new PdfSaveOptions(FlattenAnnotations: true), Ct);

        var flat = fixture.Engine.GetHandle(await fixture.OpenAsync(path));
        Assert.Empty(await flat.GetAnnotationsAsync(0, Ct));
        var pixels = await flat.RenderAsync(new PdfRenderRequest(0, 1, null, PdfRenderFlags.None, PdfRenderPurpose.Export), Ct);
        Assert.True(RenderAndTextTests.CountDarkPixels(pixels) > 20_000, "The flattened square is not part of the page content.");
        Assert.Single(await handle.GetAnnotationsAsync(0, Ct));
    }

    [Fact]
    public async Task Qpdf_WhenAbsent_IsReportedUnavailable_AndEncryptionIsNotSupported()
    {
        var document = await fixture.OpenStandardAsync();
        var options = new PdfEncryptionOptions("open", null, PdfPermissions.All);

        Assert.False(fixture.Security.IsAvailable);
        Assert.Contains("Fetch-Qpdf.ps1", fixture.Security.UnavailableReason);
        await Assert.ThrowsAsync<NotSupportedException>(() => fixture.Security.EncryptAsync(document.FilePath!, fixture.NewPath(), options, null, Ct));
        await Assert.ThrowsAsync<NotSupportedException>(() => fixture.Security.LinearizeAsync(document.FilePath!, fixture.NewPath(), null, Ct));
        var output = fixture.NewPath("never.pdf");
        var error = await Assert.ThrowsAsync<NotSupportedException>(() => fixture.Editor.SaveAsync(fixture.Engine.GetHandle(document), output, new PdfSaveOptions(Encryption: options), Ct));
        Assert.Contains("QPDF", error.Message);
        Assert.False(File.Exists(output));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(output)!));
    }

    [Fact]
    public async Task Factory_CreatesImagePagesSizedByDpi_AndBlankDocuments()
    {
        fixture.RequirePdfium();
        var images = new[]
        {
            ImageFrameBuffer.CreateFilled(300, 150, 0, 0, 255, 255), // red
            ImageFrameBuffer.CreateFilled(100, 200, 255, 0, 0, 128), // half-transparent blue
        };
        var imagePdf = fixture.NewPath("images.pdf");
        var blankPdf = fixture.NewPath("blank.pdf");

        await fixture.Factory.CreateFromImagesAsync(images, imagePdf, 150, Ct);
        await fixture.Factory.CreateBlankAsync(blankPdf, new SizeD(595, 842), 3, Ct);

        var document = await fixture.OpenAsync(imagePdf);
        var pages = await fixture.SnapshotAsync(document);
        Assert.Equal([(144d, 72d), (48d, 96d)], pages.Select(p => (Math.Round(p.Width, 2), Math.Round(p.Height, 2))));
        var pixel = (await fixture.Engine.GetHandle(document).RenderAsync(PdfRenderRequest.ForDisplay(0, 1), Ct)).GetPixel(72, 36).ToArray();
        Assert.True(pixel[2] > 200 && pixel[0] < 60 && pixel[1] < 60, $"Expected red, got {string.Join(',', pixel)}.");
        var blank = await fixture.SnapshotAsync(await fixture.OpenAsync(blankPdf));
        Assert.Equal(3, blank.Count);
        Assert.All(blank, p => Assert.Equal((595d, 842d, string.Empty), (p.Width, p.Height, p.Text)));
    }

    [Fact]
    public async Task AddPreviewClonePdf_RegistersEveryPdfService()
    {
        fixture.RequirePdfium();
        var services = new ServiceCollection();
        services.AddSingleton<IOverlaySceneGraphFactory, FakeOverlayFactory>();
        services.AddPreviewClonePdf();
        await using var provider = services.BuildServiceProvider();

        var engine = provider.GetRequiredService<IPdfEngine>();
        Assert.IsType<PdfiumEngine>(engine);
        Assert.Same(engine, Assert.Single(provider.GetServices<IDocumentEngine>()));
        Assert.Same(provider.GetRequiredService<PdfiumWorker>(), provider.GetRequiredService<PdfiumWorker>());
        Assert.IsType<PdfiumStructureEditor>(provider.GetRequiredService<IPdfStructureEditor>());
        Assert.IsType<PdfiumDocumentFactory>(provider.GetRequiredService<IPdfDocumentFactory>());
        Assert.IsType<QpdfSecurityService>(provider.GetRequiredService<IPdfSecurityService>());
        Assert.Equal(["Rotate Left", "Rotate Right", "Remove Crop"], provider.GetServices<IBatchableAction>().Select(a => a.Name));
    }
}
