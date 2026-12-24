using System.Collections.Concurrent;
using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Versioning.Tests;

/// <summary>Debounce, flush, blocking and serialisation of <see cref="AutoSaveCoordinator"/> on a fake clock.</summary>
public sealed class AutoSaveCoordinatorTests : IDisposable
{
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);
    private readonly TestDirectory _dir = new();
    private readonly FakeTimeProvider _time = new();
    private readonly ConcurrentQueue<string> _log = new();
    private readonly FakePersistenceService _persistence;
    private readonly AutoSaveCoordinator _coordinator;

    public AutoSaveCoordinatorTests()
    {
        _persistence = new FakePersistenceService(_log);
        _coordinator = new AutoSaveCoordinator(_persistence, new RecordingTracker(_log), timeProvider: _time) { Enabled = true };
    }

    public void Dispose()
    {
        _coordinator.Dispose();
        _dir.Dispose();
    }

    [Fact]
    public async Task IdleDebounce_SavesOnceAfterFiveQuietSeconds_WithTheAutoSaveReason()
    {
        var document = NewDocument("doc.pdf");
        var flushed = WaitForFlush(document);
        AttachWithoutContext(document);

        document.UndoStack.MarkDirty();
        _time.Advance(4 * Second);
        document.UndoStack.MarkDirty(); // another edit restarts the debounce
        _time.Advance(4 * Second);
        Assert.Equal(0, _persistence.SaveCount);
        _time.Advance(Second);

        var args = await flushed;
        Assert.Equal(AutoSaveTrigger.Idle, args.Trigger);
        Assert.Equal(AutoSaveOutcome.Saved, args.Result.Outcome);
        Assert.Equal(1, _persistence.SaveCount);
        Assert.Equal(["before:auto-save:doc.pdf", "inner:save", "after:doc.pdf"], _log);
        Assert.False(document.IsDirty);
        Assert.Equal(0, _time.ActiveTimers);
    }

    [Fact]
    public async Task Disabled_ArmsNoTimer_AndFlushAllDoesNothing_EnablingArmsDirtyDocuments()
    {
        var document = NewDocument("doc.pdf");
        _coordinator.Enabled = false;
        AttachWithoutContext(document);

        document.UndoStack.MarkDirty();
        _time.Advance(TimeSpan.FromMinutes(1));
        await _coordinator.FlushAllAsync(AutoSaveTrigger.Deactivated, TestContext.Current.CancellationToken);

        Assert.Equal(0, _persistence.SaveCount);
        Assert.Equal(0, _time.ActiveTimers);
        _coordinator.Enabled = true;
        Assert.Equal(1, _time.ActiveTimers);
        _coordinator.Enabled = false;
        Assert.Equal(0, _time.ActiveTimers);
    }

    [Fact]
    public async Task StagedRedactions_BlockAutoSave_SoTheAppFallsBackToExplicitSave()
    {
        var document = NewDocument("doc.pdf");
        ((PdfDocState)document.Payload).StagedRedactions.Add(new RedactionRect(Guid.NewGuid(), Guid.NewGuid(), new RectD(10, 10, 50, 20)));
        AttachWithoutContext(document);
        AutoSaveEventArgs? raised = null;
        _coordinator.Flushed += (_, e) => raised = e;
        document.UndoStack.MarkDirty();

        _time.Advance(10 * Second);
        var result = await _coordinator.FlushAsync(document, AutoSaveTrigger.Closing, TestContext.Current.CancellationToken);

        Assert.Equal(new AutoSaveResult(AutoSaveOutcome.Blocked, AutoSaveBlockReason.StagedRedactions), result);
        Assert.Same(result, raised?.Result);
        Assert.Equal(0, _persistence.SaveCount);
        Assert.True(document.IsDirty);
    }

    [Fact]
    public async Task FlushAll_OnDeactivate_SavesEveryDirtyAttachedDocument()
    {
        var a = NewDocument("a.pdf");
        var b = NewDocument("b.pdf");
        var clean = NewDocument("clean.pdf");
        foreach (var document in new[] { a, b, clean })
        {
            AttachWithoutContext(document);
        }

        a.UndoStack.MarkDirty();
        b.UndoStack.MarkDirty();

        await _coordinator.FlushAllAsync(AutoSaveTrigger.Deactivated, TestContext.Current.CancellationToken);

        Assert.Equal(2, _persistence.SaveCount);
        Assert.False(a.IsDirty);
        Assert.False(b.IsDirty);
        Assert.Equal("original", File.ReadAllText(clean.FilePath!));
        Assert.Equal(0, _time.ActiveTimers);
    }

    [Fact]
    public async Task Flush_NeverOverlapsAManualSave_AndIdleTimerWaitsWhileItRuns()
    {
        var ct = TestContext.Current.CancellationToken;
        var tracker = new RecordingTracker(_log);
        var decorator = new VersioningPersistenceService(_persistence, tracker);
        using var coordinator = new AutoSaveCoordinator(decorator, tracker, timeProvider: _time) { Enabled = true };
        var document = NewDocument("doc.pdf");
        AttachWithoutContext(document, coordinator);
        document.UndoStack.MarkDirty();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _persistence.Gate = gate;

        var manual = decorator.SaveDocumentAsync(document, ct);
        _time.Advance(5 * Second); // the idle flush sees the running save and re-arms
        var closing = coordinator.FlushAsync(document, AutoSaveTrigger.Closing, ct);
        await Task.Delay(100, ct);
        Assert.False(closing.IsCompleted);
        Assert.Single(_log, e => e == "inner:save");
        gate.SetResult();
        await manual;

        Assert.Equal(AutoSaveOutcome.NotDirty, (await closing).Outcome);
        Assert.Equal(1, _persistence.SaveCount);
        Assert.Equal(0, _time.ActiveTimers);
    }

    [Fact]
    public async Task ConcurrentFlushesOfOneDocument_SaveOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        var document = NewDocument("doc.pdf");
        AttachWithoutContext(document);
        document.UndoStack.MarkDirty();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _persistence.Gate = gate;

        var first = _coordinator.FlushAsync(document, AutoSaveTrigger.Deactivated, ct);
        var second = _coordinator.FlushAsync(document, AutoSaveTrigger.Closing, ct);
        gate.SetResult();
        var results = await Task.WhenAll(first, second);

        Assert.Equal([AutoSaveOutcome.Saved, AutoSaveOutcome.NotDirty], results.Select(r => r.Outcome));
        Assert.Equal(1, _persistence.SaveCount);
    }

    [Fact]
    public async Task FailedSave_IsReported_AndTheDocumentStaysDirty()
    {
        var document = NewDocument("doc.pdf");
        AttachWithoutContext(document);
        document.UndoStack.MarkDirty();
        _persistence.Failure = new IOException("disk full");

        var result = await _coordinator.FlushAsync(document, AutoSaveTrigger.Deactivated, TestContext.Current.CancellationToken);

        Assert.Equal(AutoSaveOutcome.Failed, result.Outcome);
        Assert.IsType<IOException>(result.Error);
        Assert.True(document.IsDirty);
        Assert.Equal("original", File.ReadAllText(document.FilePath!));
    }

    [Fact]
    public async Task SaveAVersion_SavesAndStoresAManualVersion_AfterAnAutoSavePreSnapshot()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = _dir.CreateStore(_time);
        await using var tracker = new VersionTracker(store, new NtfsFileIdentityService(), new VersionTrackerOptions { PruneInterval = TimeSpan.FromDays(3650) }, _time);
        using var coordinator = new AutoSaveCoordinator(new VersioningPersistenceService(_persistence, tracker), tracker, store, _time) { Enabled = true };
        var document = NewDocument("doc.pdf");
        document.UndoStack.MarkDirty();

        var result = await coordinator.FlushAsync(document, AutoSaveTrigger.Manual, ct);

        Assert.Equal(AutoSaveOutcome.Saved, result.Outcome);
        var list = await store.ListAsync(document.FilePath!, ct);
        Assert.Equal([VersionMark.Manual, VersionMark.LastSaved, VersionMark.None], list.Select(v => v.Mark));
        Assert.Equal([VersionReasons.Manual, VersionReasons.Saved, VersionReasons.AutoSave], list.Select(v => v.Reason));
        Assert.Equal("saved 1", await TestData.ReadAllAsync(store, list[0].Id));
        Assert.Equal(2, (await store.StatsAsync(ct)).BlobCount);
    }

    [Fact]
    public async Task IdleFlush_IsPostedToTheContextTheDocumentWasAttachedOn()
    {
        var document = NewDocument("doc.pdf");
        var context = new QueueingContext();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            _coordinator.Attach(document);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        var flushed = WaitForFlush(document);
        document.UndoStack.MarkDirty();
        _time.Advance(5 * Second);
        Assert.Equal(0, _persistence.SaveCount);

        Assert.Equal(1, context.RunPending());
        Assert.Equal(AutoSaveOutcome.Saved, (await flushed).Result.Outcome);
        Assert.Equal(1, _persistence.SaveCount);
    }

    [Fact]
    public async Task Detach_StopsTracking_AndAClosedDocumentIsBlockedAndDetached()
    {
        var document = NewDocument("doc.pdf");
        var attachment = AttachWithoutContext(document);
        Assert.Same(attachment, _coordinator.Attach(document));

        attachment.Dispose();
        document.UndoStack.MarkDirty();
        _time.Advance(10 * Second);

        Assert.False(_coordinator.IsAttached(document));
        Assert.Equal(0, _persistence.SaveCount);
        Assert.Equal(0, _time.ActiveTimers);

        var closed = NewDocument("closed.pdf");
        AttachWithoutContext(closed);
        await closed.DisposeAsync();
        var result = await _coordinator.FlushAsync(closed, AutoSaveTrigger.Closing, TestContext.Current.CancellationToken);
        Assert.Equal(AutoSaveBlockReason.Disposed, result.BlockReason);
        Assert.False(_coordinator.IsAttached(closed));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AutoSaveCoordinator(_persistence, idleDelay: TimeSpan.Zero));
    }

    private PreviewDocument NewDocument(string name) => TestData.Pdf(_dir.Write(name, "original"));

    private IDisposable AttachWithoutContext(PreviewDocument document, AutoSaveCoordinator? coordinator = null)
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            return (coordinator ?? _coordinator).Attach(document);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    private Task<AutoSaveEventArgs> WaitForFlush(PreviewDocument document)
    {
        var tcs = new TaskCompletionSource<AutoSaveEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        _coordinator.Flushed += (_, e) =>
        {
            if (ReferenceEquals(e.Document, document))
            {
                tcs.TrySetResult(e);
            }
        };
        return tcs.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    /// <summary>A UI-thread stand-in: posted callbacks run only when the test pumps them.</summary>
    private sealed class QueueingContext : SynchronizationContext
    {
        private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _queue = new();

        public override void Post(SendOrPostCallback d, object? state) => _queue.Enqueue((d, state));

        public int RunPending()
        {
            var count = 0;
            while (_queue.TryDequeue(out var item))
            {
                item.Callback(item.State);
                count++;
            }

            return count;
        }
    }
}
