using System.Collections.Concurrent;
using PreviewClone.Core.Abstractions.Persistence;

namespace PreviewClone.Versioning.Tests;

/// <summary>Hook ordering and serialisation of <see cref="VersioningPersistenceService"/>.</summary>
public sealed class PersistenceDecoratorTests : IDisposable
{
    private readonly TestDirectory _dir = new();
    private readonly ConcurrentQueue<string> _log = new();
    private readonly FakePersistenceService _inner;
    private readonly VersioningPersistenceService _service;

    public PersistenceDecoratorTests()
    {
        _inner = new FakePersistenceService(_log);
        _service = new VersioningPersistenceService(_inner, new RecordingTracker(_log));
    }

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task SaveDocument_RunsPreSaveHook_InnerSave_ThenAfterSaveHook()
    {
        var document = TestData.Pdf(_dir.Write("doc.pdf", "x"));

        var result = await _service.SaveDocumentAsync(document, TestContext.Current.CancellationToken);

        Assert.True(result.Written);
        Assert.Equal(["before:before-save:doc.pdf", "inner:save", "after:doc.pdf"], _log);
    }

    [Fact]
    public async Task SaveDocumentAs_HooksTargetTheNewPath()
    {
        var document = TestData.Pdf(_dir.Write("doc.pdf", "x"));

        await _service.SaveDocumentAsAsync(document, _dir.File("copy.pdf"), TestContext.Current.CancellationToken);

        Assert.Equal(["before:before-save:copy.pdf", "inner:saveas", "after:copy.pdf"], _log);
    }

    [Fact]
    public async Task LegacySaveAndSaveAs_UseTheSameOrdering_AndRevertPassesStraightThrough()
    {
        var document = TestData.Pdf(_dir.Write("doc.pdf", "x"));
        var ct = TestContext.Current.CancellationToken;

        await _service.SaveAsync(document, ct);
        await _service.SaveAsAsync(document, _dir.File("other.pdf"), ct);
        await _service.RevertAsync(document, ct);

        Assert.Equal(
            ["before:before-save:doc.pdf", "inner:save", "after:doc.pdf", "before:before-save:other.pdf", "inner:saveas", "after:other.pdf", "inner:revert"],
            _log);
    }

    [Fact]
    public async Task InnerFailure_Propagates_AndSkipsTheAfterSaveHook()
    {
        var document = TestData.Pdf(_dir.Write("doc.pdf", "x"));
        _inner.Failure = new IOException("disk full");

        await Assert.ThrowsAsync<IOException>(() => _service.SaveDocumentAsync(document, TestContext.Current.CancellationToken));

        Assert.Equal(["before:before-save:doc.pdf", "inner:save"], _log);
    }

    [Fact]
    public async Task ConcurrentSavesOfOneDocument_AreSerialised()
    {
        var document = TestData.Pdf(_dir.Write("doc.pdf", "x"));
        var ct = TestContext.Current.CancellationToken;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _inner.Gate = gate;

        var first = _service.SaveDocumentAsync(document, ct);
        var second = _service.SaveDocumentAsync(document, ct);
        await Task.Delay(100, ct);
        Assert.Equal(["before:before-save:doc.pdf", "inner:save"], _log); // the second save waits for the first
        gate.SetResult();
        await Task.WhenAll(first, second);

        Assert.Equal(2, _inner.SaveCount);
        Assert.Equal(["before:before-save:doc.pdf", "inner:save", "after:doc.pdf", "before:before-save:doc.pdf", "inner:save", "after:doc.pdf"], _log);
    }

    [Fact]
    public async Task ExplicitReason_IsPassedToThePreSaveHook()
    {
        var document = TestData.Pdf(_dir.Write("doc.pdf", "x"));

        await _service.SaveDocumentAsync(document, VersionReasons.AutoSave, TestContext.Current.CancellationToken);

        Assert.Equal("before:auto-save:doc.pdf", _log.First());
    }
}
