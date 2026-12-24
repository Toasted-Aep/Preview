using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Session;
using PreviewClone.Core.Versioning;

namespace PreviewClone.Core.Tests.Documents;

/// <summary>
/// A picture whose file holds more than the document (layers, further pictures, a video, finer tones) is edited as a copy: the
/// rules of the 16-bit pictures (<see cref="ReducedDepthPolicy"/>) for everything that a save would remove.
/// </summary>
public sealed class ProtectedFilePolicyTests
{
    private const PersistenceMode AutoSave = PersistenceMode.AutoSaveWithLocalSnapshots;

    public static TheoryData<FileOnlyContent> EveryContent => new(Enum.GetValues<FileOnlyContent>().Where(c => c != FileOnlyContent.None));

    [Theory]
    [MemberData(nameof(EveryContent))]
    public async Task FirstEdit_MakesACopy_AndUndoEndsIt(FileOnlyContent content)
    {
        await using var document = Document(content);
        document.PersistenceMode = AutoSave;
        Assert.True(ProtectedFilePolicy.ProtectsFile(document));
        Assert.False(ProtectedFilePolicy.SaveRequiresSaveAs(document));
        Assert.False(DocumentSaveFlow.NeedsNewFile(document, saveAs: false));
        Assert.Equal(AutoSave, ProtectedFilePolicy.Resolve(document, AutoSave));
        Assert.Equal(AutoSaveBlockReason.ForkedCopy, AutoSaveEligibility.Evaluate(document));

        document.UndoStack.MarkDirty();
        document.PersistenceMode = ProtectedFilePolicy.Resolve(document, AutoSave);
        Assert.Equal(PersistenceMode.CopyOnEditForked, document.PersistenceMode);
        Assert.True(DocumentSaveFlow.NeedsNewFile(document, saveAs: false));
        Assert.Equal(AutoSaveBlockReason.ForkedCopy, AutoSaveEligibility.Evaluate(document));

        document.UndoStack.MarkSaved();
        Assert.Equal(AutoSave, ProtectedFilePolicy.Resolve(document, AutoSave));
    }

    /// <summary>Every kind of content has a name of its own, and all messages say it.</summary>
    [Fact]
    public async Task Messages_NameWhatWouldBeLost()
    {
        var names = new HashSet<string>();
        foreach (var content in Enum.GetValues<FileOnlyContent>().Where(c => c != FileOnlyContent.None))
        {
            await using var document = Document(content);
            var name = ProtectedFilePolicy.Describe(document);
            Assert.StartsWith("its ", name, StringComparison.Ordinal);
            Assert.True(names.Add(name));
            Assert.Contains(name, ProtectedFilePolicy.ForkNotice(document), StringComparison.Ordinal);
            Assert.Contains(name, ProtectedFilePolicy.SavedCopyNote(document), StringComparison.Ordinal);
            Assert.Contains(name, ProtectedFilePolicy.OverwriteRefusal(document), StringComparison.Ordinal);
            Assert.Contains("“art.psd”", ProtectedFilePolicy.OverwriteRefusal(document), StringComparison.Ordinal);
            Assert.Null(ProtectedFilePolicy.OpenNotice(document));
        }

        await using var three = Document(FileOnlyContent.Layers | FileOnlyContent.ExtraChannels, reduced: true);
        Assert.Equal("its layers, its extra channels and its 16 bits per channel", ProtectedFilePolicy.Describe(three));
        Assert.Contains("16 bits per channel", ProtectedFilePolicy.OpenNotice(three), StringComparison.Ordinal);
    }

    /// <summary>A 16-bit picture opened with 8 bits keeps the messages it always had.</summary>
    [Fact]
    public async Task ReducedDepthAlone_KeepsItsMessages()
    {
        await using var document = Document(FileOnlyContent.None, reduced: true);
        document.UndoStack.MarkDirty();
        Assert.Equal(ReducedDepthPolicy.ForkNotice, ProtectedFilePolicy.ForkNotice(document));
        Assert.Equal(ReducedDepthPolicy.OpenNotice("art.psd"), ProtectedFilePolicy.OpenNotice(document));
        Assert.Equal(ReducedDepthPolicy.OverwriteRefusal("art.psd"), ProtectedFilePolicy.OverwriteRefusal(document));
        Assert.Equal(ReducedDepthPolicy.SavedCopyNote("art.psd"), ProtectedFilePolicy.SavedCopyNote(document));
        Assert.Equal(" (8-bit copy)", ProtectedFilePolicy.CopyNameSuffix(document));
    }

    [Theory]
    [InlineData(FileOnlyContent.Layers | FileOnlyContent.ExtraChannels, " (flat copy)")]
    [InlineData(FileOnlyContent.Video, " (copy)")]
    [InlineData(FileOnlyContent.None, "")]
    public async Task CopyName(FileOnlyContent content, string suffix)
    {
        await using var document = Document(content);
        Assert.Equal(string.Empty, ProtectedFilePolicy.CopyNameSuffix(document));
        document.UndoStack.MarkDirty();
        Assert.Equal(suffix, ProtectedFilePolicy.CopyNameSuffix(document));
    }

    [Fact]
    public async Task OtherDocuments_AreLeftAlone()
    {
        await using var untitled = Document(FileOnlyContent.Layers, path: null);
        untitled.UndoStack.MarkDirty();
        Assert.False(ProtectedFilePolicy.ProtectsFile(untitled));

        await using var locked = Document(FileOnlyContent.Layers);
        locked.UndoStack.MarkDirty();
        locked.PersistenceMode = PersistenceMode.ReadOnly;
        Assert.Equal(PersistenceMode.ReadOnly, ProtectedFilePolicy.Resolve(locked, AutoSave));

        await using var plain = Document(FileOnlyContent.None);
        plain.UndoStack.MarkDirty();
        Assert.Equal(PersistenceMode.ExplicitSave, ProtectedFilePolicy.Resolve(plain, AutoSave));
        Assert.False(DocumentSaveFlow.NeedsNewFile(plain, saveAs: false));
    }

    /// <summary>The window title and the save button follow the content, also when it is found or removed later (revert, save as).</summary>
    [Fact]
    public async Task ContentChange_IsAnnounced()
    {
        await using var document = Document(FileOnlyContent.None);
        var image = document.GetPayload<ImageDocState>();
        var changed = new List<string?>();
        image.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        image.FileOnlyContent = FileOnlyContent.Layers;
        image.FileOnlyContent = FileOnlyContent.Layers;
        Assert.Single(changed, nameof(ImageDocState.FileOnlyContent));
    }

    private static PreviewDocument Document(FileOnlyContent content, bool reduced = false, string? path = @"C:\Pictures\art.psd")
        => new(new ImageDocState([ImageFrameBuffer.Create(4, 4, PixelFormatKind.Bgra8Premultiplied)]) { IsDepthReduced = reduced, FileOnlyContent = content }, path);
}
