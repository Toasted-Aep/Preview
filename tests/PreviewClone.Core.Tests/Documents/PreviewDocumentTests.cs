using System.ComponentModel;
using PreviewClone.Core.Abstractions.Overlay;
using PreviewClone.Core.Commands;
using PreviewClone.Core.Documents;
using static PreviewClone.Core.Tests.TestSupport;

namespace PreviewClone.Core.Tests.Documents;

public sealed class PreviewDocumentTests
{
    private static RecordingCommand Cmd(string name) => new(name, []);

    [Fact]
    public void Constructor_DerivesKindNameAndViewState()
    {
        var pdf = new PreviewDocument(new PdfDocState(), @"C:\docs\Quarterly Report.pdf");
        var image = new PreviewDocument(new ImageDocState());
        var scene = new PreviewDocument(new Scene3DState());

        Assert.Equal(DocumentKind.Pdf, pdf.Kind);
        Assert.Equal("Quarterly Report.pdf", pdf.DisplayName);
        Assert.IsType<PdfViewState>(pdf.ViewState);
        Assert.Equal(DocumentKind.Image, image.Kind);
        Assert.Equal(PreviewDocument.UntitledDisplayName, image.DisplayName);
        Assert.IsType<ImageViewState>(image.ViewState);
        Assert.IsType<Scene3DViewState>(scene.ViewState);
        Assert.False(pdf.IsDirty);
        Assert.Equal(PersistenceMode.ExplicitSave, pdf.PersistenceMode);
        Assert.IsType<InMemoryOverlaySceneGraph>(pdf.Overlay);
        Assert.True(pdf.Overlay.IsEmpty);
        Assert.NotEqual(Guid.Empty, pdf.Id);
    }

    [Fact]
    public void Constructor_RejectsMismatchedViewState()
    {
        Assert.Throws<ArgumentException>(() => new PreviewDocument(new PdfDocState(), viewState: new ImageViewState()));
        Assert.Throws<ArgumentNullException>(() => new PreviewDocument(null!));
    }

    [Fact]
    public void Constructor_UsesSuppliedIdAndViewState()
    {
        var id = Guid.NewGuid();
        var view = new PdfViewState { LayoutMode = PdfLayoutMode.TwoPages };

        var doc = new PreviewDocument(new PdfDocState(), id: id, viewState: view);

        Assert.Equal(id, doc.Id);
        Assert.Same(view, doc.GetViewState<PdfViewState>());
    }

    [Fact]
    public async Task IsDirty_MirrorsUndoStackAndRaisesPropertyChanged()
    {
        var doc = new PreviewDocument(new ImageDocState());
        var changed = new List<string?>();
        ((INotifyPropertyChanged)doc).PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        await doc.UndoStack.ExecuteAsync(Cmd("Crop"), Ct);
        Assert.True(doc.IsDirty);
        Assert.True(doc.CanUndo);
        Assert.Contains(nameof(PreviewDocument.IsDirty), changed);
        Assert.Contains(nameof(PreviewDocument.CanUndo), changed);

        doc.UndoStack.MarkSaved();
        Assert.False(doc.IsDirty);

        await doc.UndoStack.UndoAsync(Ct);
        Assert.True(doc.IsDirty);
        Assert.True(doc.CanRedo);
        Assert.False(doc.CanUndo);

        await doc.UndoStack.RedoAsync(Ct);
        Assert.False(doc.IsDirty);
    }

    [Fact]
    public void FilePath_UpdatesDisplayName()
    {
        var doc = new PreviewDocument(new ImageDocState());

        doc.FilePath = @"D:\photos\beach.heic";
        Assert.Equal("beach.heic", doc.DisplayName);

        doc.FilePath = null;
        Assert.Equal(PreviewDocument.UntitledDisplayName, doc.DisplayName);
    }

    [Fact]
    public void DisplayName_BlankFallsBackToUntitled()
    {
        var doc = new PreviewDocument(new ImageDocState(), @"C:\a.png") { DisplayName = "  " };

        Assert.Equal(PreviewDocument.UntitledDisplayName, doc.DisplayName);
    }

    [Fact]
    public void ReadOnlyPersistence_IsReportedAndRaised()
    {
        var doc = new PreviewDocument(new PdfDocState());
        var changed = new List<string?>();
        ((INotifyPropertyChanged)doc).PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        doc.PersistenceMode = PersistenceMode.ReadOnly;

        Assert.True(doc.IsReadOnly);
        Assert.Equal([nameof(PreviewDocument.PersistenceMode), nameof(PreviewDocument.IsReadOnly)], changed);
    }

    [Fact]
    public void Payload_CanBeReplacedOnlyWithSameKind()
    {
        var doc = new PreviewDocument(new ImageDocState());
        var replacement = new ImageDocState();

        doc.Payload = replacement;

        Assert.Same(replacement, doc.GetPayload<ImageDocState>());
        Assert.Throws<ArgumentException>(() => doc.Payload = new PdfDocState());
        Assert.Throws<InvalidOperationException>(() => doc.GetPayload<PdfDocState>());
        Assert.Throws<InvalidOperationException>(() => doc.GetViewState<PdfViewState>());
    }

    [Fact]
    public void Capabilities_AreQueryable()
    {
        var doc = new PreviewDocument(new ImageDocState())
        {
            Capabilities = DocumentCapabilities.Rotate | DocumentCapabilities.Crop | DocumentCapabilities.Markup,
        };

        Assert.True(doc.HasCapability(DocumentCapabilities.Rotate | DocumentCapabilities.Crop));
        Assert.False(doc.HasCapability(DocumentCapabilities.Rotate | DocumentCapabilities.RemoveBackground));
        Assert.True(doc.Capabilities.HasAny(DocumentCapabilities.RemoveBackground | DocumentCapabilities.Markup));
        Assert.False(doc.Capabilities.HasAny(DocumentCapabilities.Redact | DocumentCapabilities.Encrypt));
    }

    [Fact]
    public async Task DisposeAsync_DisposesEngineHandleOnceAndClearsHistory()
    {
        var handle = new CountingHandle();
        var doc = new PreviewDocument(new PdfDocState()) { EngineHandle = handle };
        await doc.UndoStack.ExecuteAsync(Cmd("Rotate"), Ct);

        await doc.DisposeAsync();
        await doc.DisposeAsync();

        Assert.True(doc.IsDisposed);
        Assert.Equal(1, handle.DisposeCount);
        Assert.Null(doc.EngineHandle);
        Assert.False(doc.UndoStack.CanUndo);
    }

    [Fact]
    public void ToString_ContainsNameAndKind()
    {
        var doc = new PreviewDocument(new PdfDocState(), @"C:\x\file.pdf");

        Assert.StartsWith("file.pdf (Pdf, ", doc.ToString(), StringComparison.Ordinal);
    }

    private sealed class CountingHandle : IAsyncDisposable
    {
        public int DisposeCount { get; private set; }

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            return ValueTask.CompletedTask;
        }
    }
}
