using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.Documents;

namespace PreviewClone.Versioning.Tests;

/// <summary>The snapshot hooks of <see cref="VersionTracker"/> over a real store, driven through the persistence decorator.</summary>
public sealed class VersionTrackerTests : IDisposable
{
    private readonly TestDirectory _dir = new();
    private readonly FakeTimeProvider _time = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task FirstOpen_StoresLastOpened_OncePerInstance_ProtectedUntilClosed()
    {
        var path = _dir.Write("doc.pdf", "v1");
        await using var store = _dir.CreateStore(_time);
        await using var tracker = CreateTracker(store);
        var ct = TestContext.Current.CancellationToken;
        var document = TestData.Pdf(path);

        await tracker.OnDocumentOpenedAsync(document, ct);
        File.WriteAllText(path, "changed by another program");
        await tracker.OnDocumentOpenedAsync(document, ct);

        var version = Assert.Single(await store.ListAsync(path, ct));
        Assert.Equal(VersionMark.LastOpened, version.Mark);
        Assert.Equal(VersionReasons.Opened, version.Reason);
        Assert.Equal(DocumentKind.Pdf, version.DocumentKind);
        Assert.Equal("v1", await TestData.ReadAllAsync(store, version.Id));
        Assert.Equal([version.Id], tracker.GetProtectedVersions());
        Assert.Equal(version.Id, (await tracker.FindMarkedVersionAsync(document, VersionMark.LastOpened, ct))!.Id);

        tracker.OnDocumentClosed(document);

        Assert.Empty(tracker.GetProtectedVersions());
    }

    [Fact]
    public async Task Open_ContentEqualToNewestVersion_MarksItInsteadOfStoringACopy()
    {
        var path = _dir.Write("photo.png", "pixels");
        await using var store = _dir.CreateStore(_time);
        await using var tracker = CreateTracker(store);
        var ct = TestContext.Current.CancellationToken;
        var existing = await store.SnapshotAsync(new VersionSnapshotRequest(path, VersionReasons.BeforeSave), ct);

        await tracker.OnDocumentOpenedAsync(new PreviewDocument(new ImageDocState(), path), ct);

        var version = Assert.Single(await store.ListAsync(path, ct));
        Assert.Equal(existing!.Id, version.Id);
        Assert.Equal(VersionMark.LastOpened, version.Mark);
        Assert.Equal(1, (await store.StatsAsync(ct)).BlobCount);
    }

    [Fact]
    public async Task Save_StoresPreSaveAndLastSaved_AndTheChainSurvivesTheAtomicReplace()
    {
        var path = _dir.Write("doc.pdf", "original");
        await using var store = _dir.CreateStore(_time);
        await using var tracker = CreateTracker(store);
        var ct = TestContext.Current.CancellationToken;
        var service = new VersioningPersistenceService(new FakePersistenceService(), tracker);
        var document = TestData.Pdf(path);
        document.UndoStack.MarkDirty();

        await service.SaveDocumentAsync(document, ct);

        var list = await store.ListAsync(path, ct);
        Assert.Equal(["saved 1", "original"], await ContentsAsync(store, list));
        Assert.Equal([VersionMark.LastSaved, VersionMark.None], list.Select(v => v.Mark));
        Assert.Equal([VersionReasons.Saved, VersionReasons.BeforeSave], list.Select(v => v.Reason));
        var identity = new NtfsFileIdentityService().TryGetIdentity(path)!.Value;
        Assert.Equal(2, (await store.ListByIdentityAsync(identity, ct)).Count);
        Assert.Equal(1, (await store.StatsAsync(ct)).FileCount);
        Assert.False(document.IsDirty);
    }

    [Fact]
    public async Task RepeatedSaves_KeepOneLastSavedMark_AndSkipUnchangedPreSaveCopies()
    {
        var path = _dir.Write("doc.pdf", "original");
        await using var store = _dir.CreateStore(_time);
        await using var tracker = CreateTracker(store);
        var ct = TestContext.Current.CancellationToken;
        var service = new VersioningPersistenceService(new FakePersistenceService(), tracker);
        var document = TestData.Pdf(path);

        await service.SaveDocumentAsync(document, ct);
        _time.Advance(TimeSpan.FromMinutes(1));
        await service.SaveDocumentAsync(document, ct);

        var list = await store.ListAsync(path, ct);
        Assert.Equal(["saved 2", "saved 1", "original"], await ContentsAsync(store, list));
        Assert.Equal([VersionMark.LastSaved, VersionMark.None, VersionMark.None], list.Select(v => v.Mark));
        Assert.Equal("saved 2", await TestData.ReadAllAsync(store, (await tracker.FindMarkedVersionAsync(document, VersionMark.LastSaved, ct))!.Id));
    }

    [Fact]
    public async Task SaveAs_ToANewFile_TakesNoPreSaveSnapshot_OverAnExistingFile_KeepsIt()
    {
        var source = _dir.Write("source.pdf", "source");
        var existing = _dir.Write("existing.pdf", "about to be overwritten");
        await using var store = _dir.CreateStore(_time);
        await using var tracker = CreateTracker(store);
        var ct = TestContext.Current.CancellationToken;
        var service = new VersioningPersistenceService(new FakePersistenceService(), tracker);

        await service.SaveDocumentAsAsync(TestData.Pdf(source), _dir.File("new.pdf"), ct);
        await service.SaveDocumentAsAsync(TestData.Pdf(source), existing, ct);

        var created = Assert.Single(await store.ListAsync(_dir.File("new.pdf"), ct));
        Assert.Equal(VersionMark.LastSaved, created.Mark);
        Assert.Equal(["saved as", "about to be overwritten"], await ContentsAsync(store, await store.ListAsync(existing, ct)));
        Assert.Empty(await store.ListAsync(source, ct));
    }

    [Fact]
    public async Task StoreFailures_AreSwallowed_AndNeverBlockOpeningOrSaving()
    {
        var path = _dir.Write("doc.pdf", "original");
        var store = _dir.CreateStore(_time);
        await store.DisposeAsync();
        await using var tracker = CreateTracker(store);
        var ct = TestContext.Current.CancellationToken;
        var service = new VersioningPersistenceService(new FakePersistenceService(), tracker);
        var document = TestData.Pdf(path);
        document.UndoStack.MarkDirty();

        await tracker.OnDocumentOpenedAsync(document, ct);
        await service.SaveDocumentAsync(document, ct);
        await tracker.OnBeforeRestoreAsync(document, ct);

        Assert.Equal("saved 1", File.ReadAllText(path));
        Assert.False(document.IsDirty);
        Assert.Empty(tracker.GetProtectedVersions());
    }

    [Fact]
    public async Task Maintenance_PrunesOldVersions_ButNotTheLastOpenedVersionOfAnOpenDocument()
    {
        var path = _dir.Write("doc.pdf", "opened long ago");
        await using var store = _dir.CreateStore(_time);
        await using var tracker = CreateTracker(store);
        var ct = TestContext.Current.CancellationToken;
        var document = TestData.Pdf(path);
        await tracker.OnDocumentOpenedAsync(document, ct);
        var opened = Assert.Single(tracker.GetProtectedVersions());
        _time.Advance(TimeSpan.FromDays(400));
        File.WriteAllText(path, "today");
        await store.SnapshotAsync(path, VersionReasons.Saved, ct);

        Assert.Empty((await tracker.RunMaintenanceAsync(ct)).Removed);

        tracker.OnDocumentClosed(document);
        Assert.Equal([opened], (await tracker.RunMaintenanceAsync(ct)).Removed);
    }

    [Fact]
    public async Task ConcurrentOpens_OfDifferentDocuments_AreAllRecorded()
    {
        await using var store = _dir.CreateStore(_time);
        await using var tracker = CreateTracker(store);
        var ct = TestContext.Current.CancellationToken;
        var documents = Enumerable.Range(0, 8).Select(i => TestData.Pdf(_dir.Write($"doc{i}.pdf", "content " + i))).ToArray();

        await Task.WhenAll(documents.Select(d => Task.Run(() => tracker.OnDocumentOpenedAsync(d, ct), ct)));

        Assert.Equal(8, tracker.GetProtectedVersions().Count);
        Assert.Equal(new VersionStoreStats(8, 8, 8, documents.Sum(d => new FileInfo(d.FilePath!).Length), (await store.StatsAsync(ct)).StoredBytes), await store.StatsAsync(ct));
    }

    [Fact]
    public async Task RedactAndSave_TakesNoPreSaveSnapshot_AndPurgesEveryEarlierVersion()
    {
        var path = _dir.Write("statement.pdf", "account 12345678 unredacted");
        await using var store = _dir.CreateStore(_time);
        await using var tracker = CreateTracker(store);
        var ct = TestContext.Current.CancellationToken;
        var service = new VersioningPersistenceService(new FakePersistenceService(), tracker);
        var document = TestData.Pdf(path);
        await tracker.OnDocumentOpenedAsync(document, ct);
        document.UndoStack.MarkDirty();
        await service.SaveDocumentAsync(document, ct); // an ordinary save first: Last Opened, pre-save and Last Saved exist
        Assert.True((await store.ListAsync(path, ct)).Count >= 2);

        ((PdfDocState)document.Payload).StagedRedactions.Add(new RedactionRect(Guid.NewGuid(), Guid.NewGuid(), new PreviewClone.Core.Geometry.RectD(10, 10, 50, 12)));
        document.UndoStack.MarkDirty();
        var result = await service.SaveDocumentAsync(document, ct);

        Assert.True(result.RedactionsApplied);
        var remaining = Assert.Single(await store.ListAsync(path, ct));
        Assert.Equal(VersionMark.LastSaved, remaining.Mark);
        Assert.Equal(File.ReadAllText(path), await TestData.ReadAllAsync(store, remaining.Id));
        Assert.StartsWith("redacted", File.ReadAllText(path), StringComparison.Ordinal);
        Assert.Equal(1, TestData.BlobFileCount(store));
        Assert.Null(await tracker.FindMarkedVersionAsync(document, VersionMark.LastOpened, ct));
        Assert.DoesNotContain(tracker.GetProtectedVersions(), v => v != remaining.Id);
    }

    [Fact]
    public async Task RedactingSave_NeverCallsThePreSaveHook()
    {
        var log = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var path = _dir.Write("form.pdf", "secret");
        var service = new VersioningPersistenceService(new FakePersistenceService(), new RecordingTracker(log));
        var document = TestData.Pdf(path);
        ((PdfDocState)document.Payload).StagedRedactions.Add(new RedactionRect(Guid.NewGuid(), Guid.NewGuid(), new PreviewClone.Core.Geometry.RectD(0, 0, 5, 5)));
        document.UndoStack.MarkDirty();

        await service.SaveDocumentAsync(document, TestContext.Current.CancellationToken);

        Assert.Equal(["purge:form.pdf", "after:form.pdf"], log.ToArray());
    }

    private VersionTracker CreateTracker(IVersionStore store)
        => new(store, new NtfsFileIdentityService(), new VersionTrackerOptions { PruneInterval = TimeSpan.FromDays(3650) }, _time);

    private static async Task<string[]> ContentsAsync(IVersionStore store, IEnumerable<VersionInfo> versions)
    {
        var contents = new List<string>();
        foreach (var version in versions)
        {
            contents.Add(await TestData.ReadAllAsync(store, version.Id));
        }

        return [.. contents];
    }
}
