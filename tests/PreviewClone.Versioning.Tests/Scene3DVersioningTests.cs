using System.Collections.Concurrent;
using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.Documents;

namespace PreviewClone.Versioning.Tests;

/// <summary>
/// Versions of single-file USD scenes (M4-DESIGN §1 Versioning): Last Opened snapshots, Restore in place with the current file
/// kept first, and a restore whose reload fails puts the previous file back.
/// </summary>
public sealed class Scene3DVersioningTests : IDisposable
{
    private readonly TestDirectory _dir = new();
    private readonly FakeTimeProvider _time = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task FirstOpen_OfASingleFileUsd_StoresLastOpened_ButNotForMultiLayerStagesOrImports()
    {
        var ct = TestContext.Current.CancellationToken;
        var usda = _dir.Write("scene.usda", "#usda 1.0\n");
        var layered = _dir.Write("layered.usda", "#usda 1.0\n(\n    subLayers = [@sub.usda@]\n)\n");
        var ply = _dir.Write("cloud.ply", "ply\n");
        await using var store = _dir.CreateStore(_time);
        await using var tracker = new VersionTracker(store, new NtfsFileIdentityService(), new VersionTrackerOptions { PruneInterval = TimeSpan.FromDays(3650) }, _time);
        var scene = Scene(usda, Format3D.Usda);

        await tracker.OnDocumentOpenedAsync(scene, ct);
        await tracker.OnDocumentOpenedAsync(Scene(layered, Format3D.Usda, multiLayer: true), ct);
        await tracker.OnDocumentOpenedAsync(Scene(ply, Format3D.Ply), ct);

        var version = Assert.Single(await store.ListAsync(usda, ct));
        Assert.Equal((VersionMark.LastOpened, DocumentKind.Scene3D), (version.Mark, version.DocumentKind));
        Assert.Equal(version.Id, (await tracker.FindMarkedVersionAsync(scene, VersionMark.LastOpened, ct))!.Id);
        Assert.Empty(await store.ListAsync(layered, ct));
        Assert.Empty(await store.ListAsync(ply, ct));
    }

    [Fact]
    public async Task Restore_OfAScene_KeepsTheCurrentFileFirst_ThenReplacesAndReloadsIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = _dir.Write("scene.usda", "#usda 1.0\n# version one\n");
        await using var store = _dir.CreateStore(_time);
        var v1 = await store.SnapshotAsync(path, VersionReasons.Opened, ct);
        TestDirectory.ReplaceAtomically(path, "#usda 1.0\n# current\n");
        var log = new ConcurrentQueue<string>();
        var service = new VersionRestoreService(store, null, new NtfsFileIdentityService(), new FakePersistenceService(log), _time);
        var document = Scene(path, Format3D.Usda);
        document.UndoStack.MarkDirty();

        var result = await service.RestoreAsync(document, v1, ct);

        Assert.True(result.Reloaded);
        Assert.Equal("#usda 1.0\n# version one\n", File.ReadAllText(path));
        Assert.Equal(["inner:revert"], log);
        Assert.False(document.IsDirty);
        var kept = (await store.ListAsync(path, ct))[0];
        Assert.Equal(VersionMark.BeforeRestore, kept.Mark);
        Assert.Equal("#usda 1.0\n# current\n", await TestData.ReadAllAsync(store, kept.Id));
    }

    [Fact]
    public async Task Restore_WhenTheCurrentSceneCannotBeKept_LeavesTheFileAndTheDocumentUntouched()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = _dir.Write("scene.usda", "#usda 1.0\n");
        await using var store = _dir.CreateStore(_time, maxSnapshotBytes: 16);
        var v1 = await store.SnapshotAsync(path, VersionReasons.Opened, ct);
        File.WriteAllText(path, "#usda 1.0\n# the current scene is larger than the store accepts\n");
        var log = new ConcurrentQueue<string>();
        var service = new VersionRestoreService(store, null, new NtfsFileIdentityService(), new FakePersistenceService(log), _time);
        var document = Scene(path, Format3D.Usda);
        document.UndoStack.MarkDirty();

        await Assert.ThrowsAsync<IOException>(() => service.RestoreAsync(document, v1, ct));

        Assert.Equal("#usda 1.0\n# the current scene is larger than the store accepts\n", File.ReadAllText(path));
        Assert.Empty(log); // never reloaded
        Assert.True(document.IsDirty);
    }

    [Fact]
    public async Task Restore_WhoseReloadFails_PutsThePreviousFileBack_AndReloadsTheDocumentFromIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = _dir.Write("scene.usda", "#usda 1.0\n# version one\n");
        await using var store = _dir.CreateStore(_time);
        var v1 = await store.SnapshotAsync(path, VersionReasons.Opened, ct);
        TestDirectory.ReplaceAtomically(path, "#usda 1.0\n# current\n");
        var log = new ConcurrentQueue<string>();
        var persistence = new FailingFirstRevert(new FakePersistenceService(log), log);
        var service = new VersionRestoreService(store, null, new NtfsFileIdentityService(), persistence, _time);
        VersionRestoreResult? raised = null;
        service.Restored += (_, r) => raised = r;
        var document = Scene(path, Format3D.Usda);

        var ex = await Assert.ThrowsAsync<IOException>(() => service.RestoreAsync(document, v1, ct));

        Assert.Contains("put back", ex.Message, StringComparison.Ordinal);
        Assert.IsType<InvalidDataException>(ex.InnerException);
        Assert.Equal("#usda 1.0\n# current\n", File.ReadAllText(path));
        Assert.Equal(["revert failed: #usda 1.0\n# version one\n", "inner:revert"], log); // the second reload reads the file put back
        Assert.Null(raised);
        Assert.Contains(await store.ListAsync(path, ct), v => v.Mark == VersionMark.BeforeRestore);
    }

    private static PreviewDocument Scene(string path, Format3D format, bool multiLayer = false)
        => new(new Scene3DState { SourceFormat = format, IsMultiLayerUsd = multiLayer }, path);

    /// <summary>Fails the first reload (recording the file it saw), then passes through.</summary>
    private sealed class FailingFirstRevert(IDocumentPersistenceService inner, ConcurrentQueue<string> log) : IDocumentPersistenceService
    {
        private int _reverts;

        public Task SaveAsync(PreviewDocument document, CancellationToken ct) => inner.SaveAsync(document, ct);

        public Task SaveAsAsync(PreviewDocument document, string path, CancellationToken ct) => inner.SaveAsAsync(document, path, ct);

        public Task RevertAsync(PreviewDocument document, CancellationToken ct)
        {
            if (Interlocked.Increment(ref _reverts) == 1)
            {
                log.Enqueue("revert failed: " + File.ReadAllText(document.FilePath!));
                throw new InvalidDataException("The scene cannot be opened.");
            }

            return inner.RevertAsync(document, ct);
        }

        public Task<DocumentSaveResult> SaveDocumentAsync(PreviewDocument document, CancellationToken ct) => inner.SaveDocumentAsync(document, ct);

        public Task<DocumentSaveResult> SaveDocumentAsAsync(PreviewDocument document, string path, CancellationToken ct) => inner.SaveDocumentAsAsync(document, path, ct);
    }
}
