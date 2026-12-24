using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.Documents;
using PreviewClone.Versioning;

namespace PreviewClone.Export.Tests;

/// <summary>
/// The persistence layer itself marks the state it wrote as saved, for every document kind it writes and every way to save
/// (review finding F5): the App does not do it, because its mark would also cover an edit made while the file was written,
/// which the window would then drop on closing without a question.
/// </summary>
public sealed class SavedStateTests : IDisposable
{
    private readonly string _folder = TestDocs.NewFolder();
    private readonly FakeCodecRegistry _codecs = TestDocs.Codecs();
    private readonly FakePdfEngine _engine = new();
    private readonly FakePdfEditor _editor = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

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

    [Theory]
    [InlineData("photo.png", "save")]
    [InlineData("photo.png", "save as")]
    [InlineData("photo.jpg", "save as png")]
    [InlineData("photo.png", "auto-save")]
    [InlineData("doc.pdf", "save")]
    [InlineData("doc.pdf", "save as")]
    [InlineData("doc.pdf", "auto-save")]
    public async Task EveryWayToSave_LeavesTheDocumentClean(string name, string way)
    {
        await using var document = await OpenEditedAsync(name);

        await SaveAsync(document, way);

        Assert.False(document.IsDirty);
        Assert.StartsWith("FAKE", await File.ReadAllTextAsync(document.FilePath!, Ct), StringComparison.Ordinal);
        await document.UndoStack.UndoAsync(Ct);
        Assert.True(document.IsDirty); // the mark is on the state that was written, not on the whole history
    }

    [Theory]
    [InlineData("photo.png", "save")]
    [InlineData("photo.png", "save as")]
    [InlineData("photo.jpg", "save as png")]
    [InlineData("photo.png", "auto-save")]
    [InlineData("doc.pdf", "save")]
    [InlineData("doc.pdf", "save as")]
    [InlineData("doc.pdf", "auto-save")]
    public async Task AnEditMadeWhileTheFileIsWritten_KeepsTheDocumentEdited(string name, string way)
    {
        await using var document = await OpenEditedAsync(name);
        void Edit() => TestDocs.MakeDirtyAsync(document).GetAwaiter().GetResult();
        _codecs.BeforeEncode = _ => Edit();
        _editor.WhileSaving = Edit;

        await SaveAsync(document, way);

        Assert.True(document.IsDirty);
        await document.UndoStack.UndoAsync(Ct);
        Assert.False(document.IsDirty); // without the late edit it is what the file holds
    }

    private async Task SaveAsync(PreviewDocument document, string way)
    {
        var service = new VersioningPersistenceService(new DocumentPersistenceService(_codecs, _engine, _editor, [(IDocumentEngine)_engine]), NullVersionTracker.Instance);
        switch (way)
        {
            case "save":
                Assert.True((await service.SaveDocumentAsync(document, Ct)).Written);
                break;
            case "save as":
                Assert.True((await service.SaveDocumentAsAsync(document, Path.Combine(_folder, "copy" + Path.GetExtension(document.FilePath)), Ct)).Written);
                break;
            case "save as png":
                // What the App does after the question about transparency in a JPEG.
                Assert.True((await service.SaveDocumentAsAsync(document, Path.Combine(_folder, "copy.png"), Ct)).Written);
                break;
            case "auto-save":
                using (var coordinator = new AutoSaveCoordinator(service, NullVersionTracker.Instance) { Enabled = true })
                {
                    coordinator.Attach(document);
                    var result = await coordinator.FlushAsync(document, AutoSaveTrigger.Closing, Ct);
                    Assert.Equal(AutoSaveOutcome.Saved, result.Outcome);
                }

                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(way));
        }
    }

    private async Task<PreviewDocument> OpenEditedAsync(string name)
    {
        var path = Path.Combine(_folder, name);
        await File.WriteAllTextAsync(path, name.EndsWith(".pdf", StringComparison.Ordinal) ? "FAKEPDF:2" : "original", Ct);
        var document = name.EndsWith(".pdf", StringComparison.Ordinal)
            ? TestDocs.Pdf(2, path)
            : TestDocs.Image(path, formatId: name.EndsWith(".png", StringComparison.Ordinal) ? WellKnownFormatIds.Png : WellKnownFormatIds.Jpeg);
        await TestDocs.MakeDirtyAsync(document);
        return document;
    }
}
