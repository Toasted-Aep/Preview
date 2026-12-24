using System.Collections.Concurrent;
using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.Documents;

namespace PreviewClone.Versioning.Tests;

/// <summary>Restore and Restore a Copy through <see cref="VersionRestoreService"/>.</summary>
public sealed class VersionRestoreServiceTests : IDisposable
{
    private readonly TestDirectory _dir = new();
    private readonly FakeTimeProvider _time = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task Restore_SnapshotsTheCurrentState_ReplacesTheFile_ReloadsAndRaisesRestored()
    {
        var path = _dir.Write("doc.pdf", "version one");
        var ct = TestContext.Current.CancellationToken;
        await using var store = _dir.CreateStore(_time);
        await using var tracker = new VersionTracker(store, new NtfsFileIdentityService(), new VersionTrackerOptions { PruneInterval = TimeSpan.FromDays(3650) }, _time);
        var log = new ConcurrentQueue<string>();
        var service = new VersionRestoreService(store, tracker, new NtfsFileIdentityService(), new FakePersistenceService(log), _time);
        VersionRestoreResult? raised = null;
        service.Restored += (_, r) => raised = r;
        var v1 = await store.SnapshotAsync(path, VersionReasons.Opened, ct);
        File.WriteAllText(path, "current state");
        var document = TestData.Pdf(path);
        document.UndoStack.MarkDirty();

        var result = await service.RestoreAsync(document, v1, ct);

        Assert.Equal("version one", File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(_dir.Path)); // no temporary sibling left behind
        Assert.True(result.Reloaded);
        Assert.Same(result, raised);
        Assert.Equal(v1, result.Version.Id);
        Assert.Equal(["inner:revert"], log);
        Assert.False(document.IsDirty);
        var list = await store.ListAsync(path, ct);
        Assert.Equal(VersionMark.BeforeRestore, list[0].Mark);
        Assert.Equal("current state", await TestData.ReadAllAsync(store, list[0].Id));
        var identity = new NtfsFileIdentityService().TryGetIdentity(path)!.Value;
        Assert.Equal(2, (await store.ListByIdentityAsync(identity, ct)).Count); // the chain follows the replaced file
    }

    [Fact]
    public async Task Restore_WhenTheCurrentStateCannotBeKept_LeavesTheFileUntouched()
    {
        var path = _dir.Write("doc.pdf", "v1");
        var ct = TestContext.Current.CancellationToken;
        await using var store = _dir.CreateStore(_time, maxSnapshotBytes: 16);
        var v1 = await store.SnapshotAsync(path, VersionReasons.Opened, ct);
        File.WriteAllText(path, "the current state is too large for the store");
        var log = new ConcurrentQueue<string>();
        var service = new VersionRestoreService(store, null, new NtfsFileIdentityService(), new FakePersistenceService(log), _time);

        await Assert.ThrowsAsync<IOException>(() => service.RestoreAsync(TestData.Pdf(path), v1, ct));

        Assert.Equal("the current state is too large for the store", File.ReadAllText(path));
        Assert.Empty(log); // no reload either
    }

    [Fact]
    public async Task Restore_RejectsReadOnlyDocuments_DocumentsWithoutAFile_AndUnknownVersions()
    {
        var path = _dir.Write("doc.pdf", "x");
        var ct = TestContext.Current.CancellationToken;
        await using var store = _dir.CreateStore(_time);
        var service = new VersionRestoreService(store, timeProvider: _time);
        var readOnly = TestData.Pdf(path);
        readOnly.PersistenceMode = PersistenceMode.ReadOnly;

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RestoreAsync(readOnly, new VersionId(1), ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RestoreAsync(TestData.Pdf(null), new VersionId(1), ct));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.RestoreAsync(TestData.Pdf(path), new VersionId(42), ct));
        Assert.Equal("x", File.ReadAllText(path));
    }

    [Fact]
    public async Task RestoreCopy_WritesANamedSibling_WithoutTouchingTheOriginal_OrOverwritingAnEarlierCopy()
    {
        var path = _dir.Write("doc.pdf", "version one");
        var ct = TestContext.Current.CancellationToken;
        await using var store = _dir.CreateStore(_time);
        var service = new VersionRestoreService(store, timeProvider: _time);
        var v1 = await store.SnapshotAsync(path, VersionReasons.Opened, ct);
        File.WriteAllText(path, "current state");

        var copy = await service.RestoreCopyAsync(TestData.Pdf(path), v1, ct);
        var second = await service.RestoreCopyAsync(path, v1, ct);

        Assert.Equal(_dir.File("doc (restored 2026-12-07 1200).pdf"), copy);
        Assert.Equal(_dir.File("doc (restored 2026-12-07 1200) (2).pdf"), second);
        Assert.Equal("version one", File.ReadAllText(copy));
        Assert.Equal("version one", File.ReadAllText(second));
        Assert.Equal("current state", File.ReadAllText(path));
    }

    [Fact]
    public void BuildRestoredCopyName_UsesTheLocalTimeStamp_AndKeepsInnerDots()
        => Assert.Equal(
            "Report.final (restored 2026-03-04 0905).pdf",
            VersionRestoreService.BuildRestoredCopyName(@"C:\Docs\Report.final.pdf", new DateTimeOffset(2026, 3, 4, 9, 5, 0, TimeSpan.FromHours(1))));
}
