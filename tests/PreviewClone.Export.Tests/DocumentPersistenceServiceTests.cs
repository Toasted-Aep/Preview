using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Documents;

namespace PreviewClone.Export.Tests;

public sealed class DocumentPersistenceServiceTests : IDisposable
{
    private readonly string _folder = TestDocs.NewFolder();
    private readonly FakeCodecRegistry _codecs = TestDocs.Codecs();
    private readonly FakePdfEngine _engine = new();
    private readonly FakePdfEditor _editor = new();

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
    public async Task Save_ReadOnlyDocument_IsRefused()
    {
        var path = await SeedAsync("locked.jpg", "original");
        var doc = TestDocs.Image(path);
        doc.PersistenceMode = PersistenceMode.ReadOnly;
        await TestDocs.MakeDirtyAsync(doc);

        await Assert.ThrowsAsync<InvalidOperationException>(() => Service().SaveAsync(doc, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service().SaveAsAsync(doc, Path.Combine(_folder, "copy.jpg"), default));
        Assert.Equal("original", await File.ReadAllTextAsync(path));
        Assert.True(doc.IsDirty);
    }

    [Fact]
    public async Task ForkedDocument_RequiresSaveAs_ThenBecomesExplicitSave()
    {
        var doc = TestDocs.Image(await SeedAsync("scene.png", "original"), formatId: "png");
        doc.PersistenceMode = PersistenceMode.CopyOnEditForked;
        await TestDocs.MakeDirtyAsync(doc);
        var target = Path.Combine(_folder, "fork.png");

        await Assert.ThrowsAsync<InvalidOperationException>(() => Service().SaveAsync(doc, default));
        await Service().SaveAsAsync(doc, target, default);

        Assert.Equal(target, doc.FilePath);
        Assert.Equal(PersistenceMode.ExplicitSave, doc.PersistenceMode);
        Assert.False(doc.IsDirty);
        Assert.StartsWith("FAKE:png:", await File.ReadAllTextAsync(target), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Save_Image_ReencodesInOriginalFormatAtomicallyAndMarksSaved()
    {
        var path = await SeedAsync("photo.jpg", "original");
        var doc = TestDocs.Image(path);
        await TestDocs.MakeDirtyAsync(doc);

        await Service().SaveAsync(doc, default);

        var encode = Assert.Single(_codecs.Encodes);
        Assert.Equal("jpeg", encode.Options.FormatId);
        Assert.Equal(300, encode.Options.DpiX);
        Assert.StartsWith("FAKE:jpeg:1", await File.ReadAllTextAsync(path), StringComparison.Ordinal);
        Assert.False(doc.IsDirty);
        Assert.Equal([path], Directory.GetFiles(_folder));
    }

    [Fact]
    public async Task Save_Image_BurnsMarkupInThroughRasterizerWithoutChangingTheDocument()
    {
        var path = await SeedAsync("marked.jpg", "original");
        var doc = TestDocs.Image(path);
        var original = doc.GetPayload<ImageDocState>().Frames[0];
        await TestDocs.MakeDirtyAsync(doc);
        var rasterizer = new MarkingRasterizer();

        await new DocumentPersistenceService(_codecs, _engine, _editor, [(IDocumentEngine)_engine], rasterizer: rasterizer).SaveAsync(doc, default);

        var written = Assert.Single(Assert.Single(_codecs.Encodes).Frames);
        Assert.Same(rasterizer.Output, written);
        Assert.Equal([0], rasterizer.FrameIndices);
        Assert.Same(original, doc.GetPayload<ImageDocState>().Frames[0]);
    }

    [Fact]
    public async Task Save_TransparentPixelsIntoOpaqueFormat_SurfacesAlphaGuardrail()
    {
        var path = await SeedAsync("cutout.jpg", "original");
        var doc = TestDocs.Image(path, ImageFrameBuffer.CreateFilled(4, 4, 0, 0, 0, 0));
        await TestDocs.MakeDirtyAsync(doc);

        var ex = await Assert.ThrowsAsync<AlphaGuardrailException>(() => Service().SaveAsync(doc, default));

        Assert.True(ex.Decision.IsConversionRequired);
        Assert.Equal(WellKnownFormatIds.Jpeg, ex.FormatId);
        Assert.Equal("original", await File.ReadAllTextAsync(path));
        Assert.True(doc.IsDirty);

        var png = Path.Combine(_folder, "cutout.png");
        await Service().SaveAsAsync(doc, png, default);
        Assert.True(Assert.Single(_codecs.Encodes).Options.IncludeAlpha);
        Assert.Equal("png", doc.GetPayload<ImageDocState>().SourceFormatId);
        Assert.True(doc.GetPayload<ImageDocState>().SourceHasAlpha);
    }

    [Fact]
    public async Task Save_Pdf_WritesOverlayAnnotationsBeforeSaving()
    {
        var path = await SeedAsync("doc.pdf", "FAKEPDF:2");
        var doc = TestDocs.Pdf(2, path);
        var handle = (FakePdfHandle)doc.EngineHandle!;
        handle.Annotations[0] = [TestDocs.Note(0)]; // Markup the user has since deleted.
        doc.Overlay.LoadFrom([TestDocs.Note(1), TestDocs.Note(1)]);
        await TestDocs.MakeDirtyAsync(doc);

        await Service().SaveAsync(doc, default);

        Assert.Equal(["annotations:0:0", "annotations:1:2", "save"], _editor.Calls);
        Assert.False(doc.IsDirty);
        await Assert.ThrowsAsync<NotSupportedException>(() => Service().SaveAsAsync(doc, Path.Combine(_folder, "doc.png"), default));
    }

    [Fact]
    public async Task SaveAs_CleanDocumentInSameFormat_CopiesBytesWithoutReencoding()
    {
        var path = await SeedAsync("photo.jpg", "original bytes");
        var doc = TestDocs.Image(path);
        var target = Path.Combine(_folder, "copy.jpeg");

        await Service().SaveAsAsync(doc, target, default);

        Assert.Empty(_codecs.Encodes);
        Assert.Equal("original bytes", await File.ReadAllTextAsync(target));
        Assert.Equal(target, doc.FilePath);
    }

    [Fact]
    public async Task Save_MultiFrameIntoSingleFrameFormat_IsNotSupported()
    {
        var path = await SeedAsync("anim.jpg", "original");
        var doc = new PreviewDocument(new ImageDocState([ImageFrameBuffer.CreateFilled(2, 2, 1, 1, 1, 255), ImageFrameBuffer.CreateFilled(2, 2, 2, 2, 2, 255)]) { SourceFormatId = "jpeg" }, path);
        await TestDocs.MakeDirtyAsync(doc);

        await Assert.ThrowsAsync<NotSupportedException>(() => Service().SaveAsync(doc, default));
        Assert.Equal("original", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task Revert_Pdf_ReopensFileSwapsHandleAndClearsHistory()
    {
        var path = await SeedAsync("doc.pdf", "FAKEPDF:4");
        var doc = TestDocs.Pdf(2, path);
        var oldHandle = (FakePdfHandle)doc.EngineHandle!;
        doc.Overlay.LoadFrom([TestDocs.Note(0)]);
        doc.ViewState.ActiveIndex = 1;
        await TestDocs.MakeDirtyAsync(doc);

        await Service().RevertAsync(doc, default);

        Assert.Equal(4, doc.GetPayload<PdfDocState>().PageCount);
        Assert.True(oldHandle.IsDisposed);
        Assert.Equal(4, ((FakePdfHandle)doc.EngineHandle!).PageCount);
        Assert.False(((FakePdfHandle)doc.EngineHandle!).IsDisposed);
        Assert.True(doc.Overlay.IsEmpty);
        Assert.False(doc.IsDirty);
        Assert.False(doc.CanUndo);
    }

    [Fact]
    public async Task Revert_Image_UsesImageEngineOrCodecFallback()
    {
        var path = await SeedAsync("photo.png", "bytes");
        var withEngine = TestDocs.Image(path, formatId: "png");
        var withCodecs = TestDocs.Image(path, formatId: "png");
        await TestDocs.MakeDirtyAsync(withEngine);
        await TestDocs.MakeDirtyAsync(withCodecs);

        await new DocumentPersistenceService(_codecs, engines: [new FakeImageEngine()]).RevertAsync(withEngine, default);
        await new DocumentPersistenceService(_codecs).RevertAsync(withCodecs, default);

        Assert.Equal(2, withEngine.GetPayload<ImageDocState>().PixelWidth);
        Assert.Equal(3, withCodecs.GetPayload<ImageDocState>().PixelWidth);
        Assert.False(withEngine.IsDirty || withCodecs.IsDirty);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service().RevertAsync(TestDocs.Image(null), default));
    }

    private DocumentPersistenceService Service() => new(_codecs, _engine, _editor, [(IDocumentEngine)_engine]);

    private async Task<string> SeedAsync(string name, string content)
    {
        var path = Path.Combine(_folder, name);
        await File.WriteAllTextAsync(path, content);
        return path;
    }
}
