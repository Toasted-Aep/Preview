using PreviewClone.Core.Commands;
using static PreviewClone.Core.Tests.TestSupport;

namespace PreviewClone.Core.Tests.Commands;

public sealed class UnifiedCommandStackTests
{
    private readonly List<string> _log = [];

    private RecordingCommand Cmd(string name) => new(name, _log);

    /// <summary>A command that merges any later command with the same description.</summary>
    private static DelegateCommand Mergeable(string name, Counter counter, int delta = 1)
        => new(name, CommandCategory.Raster, () => counter.Value += delta, () => counter.Value -= delta, next => next.Description == name);

    [Fact]
    public void NewStack_IsEmptyAndClean()
    {
        var stack = new UnifiedCommandStack();

        Assert.False(stack.CanUndo);
        Assert.False(stack.CanRedo);
        Assert.False(stack.IsDirty);
        Assert.False(stack.IsBusy);
        Assert.False(stack.IsInTransaction);
        Assert.Null(stack.UndoDescription);
        Assert.Null(stack.RedoDescription);
        Assert.Equal(UnifiedCommandStack.DefaultCapacity, stack.Capacity);
        Assert.Equal(200, UnifiedCommandStack.DefaultCapacity);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void Constructor_RejectsCapacityBelowOne(int capacity)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new UnifiedCommandStack(capacity));
    }

    [Fact]
    public async Task Execute_RunsCommandAndRecordsIt()
    {
        var stack = new UnifiedCommandStack();
        var cmd = Cmd("Rotate Left");

        await stack.ExecuteAsync(cmd, Ct);

        Assert.Equal(1, cmd.ExecuteCount);
        Assert.True(stack.CanUndo);
        Assert.False(stack.CanRedo);
        Assert.True(stack.IsDirty);
        Assert.Equal("Rotate Left", stack.UndoDescription);
        Assert.Equal(1, stack.UndoCount);
    }

    [Fact]
    public async Task Execute_NullCommand_Throws()
    {
        var stack = new UnifiedCommandStack();

        await Assert.ThrowsAsync<ArgumentNullException>(() => stack.ExecuteAsync(null!, Ct));
    }

    [Fact]
    public async Task UndoAndRedo_ReverseAndReapplyInOrder()
    {
        var stack = new UnifiedCommandStack();
        await stack.ExecuteAsync(Cmd("A"), Ct);
        await stack.ExecuteAsync(Cmd("B"), Ct);

        Assert.True(await stack.UndoAsync(Ct));
        Assert.Equal("A", stack.UndoDescription);
        Assert.Equal("B", stack.RedoDescription);
        Assert.True(await stack.UndoAsync(Ct));
        Assert.False(stack.CanUndo);
        Assert.True(await stack.RedoAsync(Ct));
        Assert.True(await stack.RedoAsync(Ct));
        Assert.False(stack.CanRedo);

        Assert.Equal(["exec:A", "exec:B", "undo:B", "undo:A", "exec:A", "exec:B"], _log);
    }

    [Fact]
    public async Task UndoAndRedo_OnEmptyStack_ReturnFalse()
    {
        var stack = new UnifiedCommandStack();

        Assert.False(await stack.UndoAsync(Ct));
        Assert.False(await stack.RedoAsync(Ct));
        Assert.Empty(_log);
    }

    [Fact]
    public async Task Execute_ClearsRedoHistory()
    {
        var stack = new UnifiedCommandStack();
        await stack.ExecuteAsync(Cmd("A"), Ct);
        await stack.ExecuteAsync(Cmd("B"), Ct);
        await stack.UndoAsync(Ct);

        await stack.ExecuteAsync(Cmd("C"), Ct);

        Assert.False(stack.CanRedo);
        Assert.Equal(["C", "A"], stack.GetUndoDescriptions());
    }

    [Fact]
    public async Task Descriptions_AreListedMostRecentFirstAndNextRedoFirst()
    {
        var stack = new UnifiedCommandStack();
        foreach (var name in new[] { "A", "B", "C", "D" })
        {
            await stack.ExecuteAsync(Cmd(name), Ct);
        }

        await stack.UndoAsync(Ct);
        await stack.UndoAsync(Ct);

        Assert.Equal(["B", "A"], stack.GetUndoDescriptions());
        Assert.Equal(["C", "D"], stack.GetRedoDescriptions());
        Assert.Equal(2, stack.RedoCount);
    }

    [Fact]
    public async Task FailureDuringExecute_IsNotPushedAndRedoIsKept()
    {
        var stack = new UnifiedCommandStack();
        await stack.ExecuteAsync(Cmd("A"), Ct);
        await stack.ExecuteAsync(Cmd("B"), Ct);
        await stack.UndoAsync(Ct);
        var failing = Cmd("C");
        failing.FailOnExecute = true;

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => stack.ExecuteAsync(failing, Ct));

        Assert.Equal("C failed to execute.", ex.Message);
        Assert.Equal(1, stack.UndoCount);
        Assert.Equal("A", stack.UndoDescription);
        Assert.True(stack.CanRedo);
        Assert.Equal("B", stack.RedoDescription);
        Assert.False(stack.IsBusy);
    }

    [Fact]
    public async Task FailureDuringExecute_LeavesCleanDocumentClean()
    {
        var stack = new UnifiedCommandStack();
        var failing = Cmd("X");
        failing.FailOnExecute = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => stack.ExecuteAsync(failing, Ct));

        Assert.False(stack.IsDirty);
        Assert.False(stack.CanUndo);
    }

    [Fact]
    public async Task FailureDuringUndo_KeepsCommandOnUndoStack()
    {
        var stack = new UnifiedCommandStack();
        var cmd = Cmd("A");
        await stack.ExecuteAsync(cmd, Ct);
        cmd.FailOnUndo = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => stack.UndoAsync(Ct));

        Assert.True(stack.CanUndo);
        Assert.False(stack.CanRedo);
        Assert.False(stack.IsBusy);
    }

    [Fact]
    public async Task FailureDuringRedo_KeepsCommandOnRedoStack()
    {
        var stack = new UnifiedCommandStack();
        var cmd = Cmd("A");
        await stack.ExecuteAsync(cmd, Ct);
        await stack.UndoAsync(Ct);
        cmd.FailOnExecute = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => stack.RedoAsync(Ct));

        Assert.True(stack.CanRedo);
        Assert.False(stack.CanUndo);
    }

    [Fact]
    public async Task Execute_WithCancelledToken_DoesNotRunOrRecord()
    {
        var stack = new UnifiedCommandStack();
        var cmd = Cmd("A");
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stack.ExecuteAsync(cmd, cts.Token));

        Assert.Equal(0, cmd.ExecuteCount);
        Assert.False(stack.CanUndo);
        Assert.False(stack.IsBusy);
    }

    [Fact]
    public async Task Merge_CoalescesContinuousEditsIntoOneStep()
    {
        var stack = new UnifiedCommandStack();
        var counter = new Counter();

        await stack.ExecuteAsync(Mergeable("Drag", counter), Ct);
        await stack.ExecuteAsync(Mergeable("Drag", counter), Ct);
        await stack.ExecuteAsync(Mergeable("Drag", counter), Ct);

        Assert.Equal(3, counter.Value);
        Assert.Equal(1, stack.UndoCount);
    }

    [Fact]
    public async Task Merge_IsOfferedOnlyToTheTopEntry()
    {
        var stack = new UnifiedCommandStack();
        var counter = new Counter();
        await stack.ExecuteAsync(Mergeable("Drag", counter), Ct);
        await stack.ExecuteAsync(counter.Add(10, "Other"), Ct);

        await stack.ExecuteAsync(Mergeable("Drag", counter), Ct);

        Assert.Equal(3, stack.UndoCount);
    }

    [Fact]
    public async Task Merge_IsNotAttemptedRightAfterAnUndo()
    {
        var stack = new UnifiedCommandStack();
        var counter = new Counter();
        await stack.ExecuteAsync(Mergeable("Drag", counter), Ct);
        await stack.ExecuteAsync(counter.Add(5, "Other"), Ct);
        await stack.UndoAsync(Ct);

        await stack.ExecuteAsync(Mergeable("Drag", counter), Ct);

        Assert.Equal(2, stack.UndoCount);
        Assert.False(stack.CanRedo);
        Assert.Equal(2, counter.Value);
    }

    [Fact]
    public async Task Merge_NeverAbsorbsIntoTheSavePoint()
    {
        var stack = new UnifiedCommandStack();
        var counter = new Counter();
        await stack.ExecuteAsync(Mergeable("Drag", counter), Ct);
        stack.MarkSaved();

        await stack.ExecuteAsync(Mergeable("Drag", counter), Ct);

        Assert.Equal(2, stack.UndoCount);
        Assert.True(stack.IsDirty);
        await stack.UndoAsync(Ct);
        Assert.False(stack.IsDirty);
        Assert.Equal(1, counter.Value);
    }

    [Fact]
    public async Task Merge_AfterCapturingASavePoint_KeepsTheDocumentDirty()
    {
        var stack = new UnifiedCommandStack();
        var counter = new Counter();
        await stack.ExecuteAsync(Mergeable("Drag", counter), Ct);
        var savePoint = stack.GetCurrentSavePoint();

        // The edit arrives while the asynchronous save is writing the state identified by savePoint.
        await stack.ExecuteAsync(Mergeable("Drag", counter), Ct);
        stack.MarkSaved(savePoint);

        Assert.Equal(1, stack.UndoCount);
        Assert.True(stack.IsDirty);
    }

    [Fact]
    public async Task IsDirty_FollowsSavePointAcrossUndoAndRedo()
    {
        var stack = new UnifiedCommandStack();
        await stack.ExecuteAsync(Cmd("A"), Ct);
        await stack.ExecuteAsync(Cmd("B"), Ct);
        stack.MarkSaved();
        Assert.False(stack.IsDirty);

        await stack.UndoAsync(Ct);
        Assert.True(stack.IsDirty);
        await stack.UndoAsync(Ct);
        Assert.True(stack.IsDirty);
        await stack.RedoAsync(Ct);
        Assert.True(stack.IsDirty);
        await stack.RedoAsync(Ct);
        Assert.False(stack.IsDirty);
    }

    [Fact]
    public async Task IsDirty_UndoBackToOriginalStateIsClean()
    {
        var stack = new UnifiedCommandStack();
        await stack.ExecuteAsync(Cmd("A"), Ct);
        await stack.ExecuteAsync(Cmd("B"), Ct);

        await stack.UndoAsync(Ct);
        await stack.UndoAsync(Ct);

        Assert.False(stack.IsDirty);
    }

    [Fact]
    public async Task IsDirty_NewBranchAfterUndoPastSavePoint_MakesSavePointUnreachable()
    {
        var stack = new UnifiedCommandStack();
        await stack.ExecuteAsync(Cmd("A"), Ct);
        await stack.ExecuteAsync(Cmd("B"), Ct);
        stack.MarkSaved();
        await stack.UndoAsync(Ct);

        await stack.ExecuteAsync(Cmd("C"), Ct);
        Assert.True(stack.IsDirty);
        await stack.UndoAsync(Ct);
        Assert.True(stack.IsDirty);
        await stack.UndoAsync(Ct);
        Assert.True(stack.IsDirty);
    }

    [Fact]
    public async Task MarkSaved_WithEarlierSavePoint_KeepsLaterEditsDirty()
    {
        var stack = new UnifiedCommandStack();
        await stack.ExecuteAsync(Cmd("A"), Ct);
        var savePoint = stack.GetCurrentSavePoint();
        await stack.ExecuteAsync(Cmd("B"), Ct);

        stack.MarkSaved(savePoint);

        Assert.True(stack.IsDirty);
        await stack.UndoAsync(Ct);
        Assert.False(stack.IsDirty);
    }

    [Fact]
    public async Task MarkDirty_MakesStackDirtyUntilNextSave()
    {
        var stack = new UnifiedCommandStack();
        stack.MarkDirty();
        Assert.True(stack.IsDirty);

        await stack.ExecuteAsync(Cmd("A"), Ct);
        await stack.UndoAsync(Ct);
        Assert.True(stack.IsDirty);

        stack.MarkSaved();
        Assert.False(stack.IsDirty);
    }

    [Fact]
    public async Task CapacityOverflow_DropsOldestAndMakesInitialSavePointUnreachable()
    {
        var stack = new UnifiedCommandStack(capacity: 3);
        foreach (var name in new[] { "1", "2", "3", "4", "5" })
        {
            await stack.ExecuteAsync(Cmd(name), Ct);
        }

        Assert.Equal(3, stack.UndoCount);
        Assert.Equal(["5", "4", "3"], stack.GetUndoDescriptions());

        while (await stack.UndoAsync(Ct))
        {
        }

        Assert.Equal(["undo:5", "undo:4", "undo:3"], _log.Where(l => l.StartsWith("undo:", StringComparison.Ordinal)));
        Assert.True(stack.IsDirty);
    }

    [Fact]
    public async Task CapacityOverflow_SavePointInsideWindowStaysReachable()
    {
        var stack = new UnifiedCommandStack(capacity: 2);
        await stack.ExecuteAsync(Cmd("A"), Ct);
        stack.MarkSaved();
        await stack.ExecuteAsync(Cmd("B"), Ct);
        await stack.ExecuteAsync(Cmd("C"), Ct);

        Assert.Equal(["C", "B"], stack.GetUndoDescriptions());
        await stack.UndoAsync(Ct);
        Assert.True(stack.IsDirty);
        await stack.UndoAsync(Ct);
        Assert.False(stack.IsDirty);
        Assert.False(stack.CanUndo);
    }

    [Fact]
    public async Task CapacityOverflow_DroppingTheSavedStateKeepsDocumentDirty()
    {
        var stack = new UnifiedCommandStack(capacity: 2);
        await stack.ExecuteAsync(Cmd("A"), Ct);
        stack.MarkSaved();
        await stack.ExecuteAsync(Cmd("B"), Ct);
        await stack.ExecuteAsync(Cmd("C"), Ct);
        await stack.ExecuteAsync(Cmd("D"), Ct);

        await stack.UndoAsync(Ct);
        await stack.UndoAsync(Ct);

        // State "A" was dropped with the oldest entry: the earliest reachable state is "after B".
        Assert.False(stack.CanUndo);
        Assert.True(stack.IsDirty);
    }

    [Fact]
    public async Task LoweringCapacity_TrimsRedoFirstThenOldestUndo()
    {
        var stack = new UnifiedCommandStack(capacity: 5);
        foreach (var name in new[] { "A", "B", "C", "D" })
        {
            await stack.ExecuteAsync(Cmd(name), Ct);
        }

        await stack.UndoAsync(Ct);

        stack.Capacity = 2;

        Assert.Equal(2, stack.Capacity);
        Assert.Equal(0, stack.RedoCount);
        Assert.Equal(["C", "B"], stack.GetUndoDescriptions());
    }

    [Fact]
    public void Capacity_RejectsValuesBelowOne()
    {
        var stack = new UnifiedCommandStack();

        Assert.Throws<ArgumentOutOfRangeException>(() => stack.Capacity = 0);
    }

    [Fact]
    public async Task Clear_DiscardsHistoryAndKeepsCleanDocumentClean()
    {
        var stack = new UnifiedCommandStack();
        await stack.ExecuteAsync(Cmd("A"), Ct);
        stack.MarkSaved();

        stack.Clear();

        Assert.False(stack.CanUndo);
        Assert.False(stack.CanRedo);
        Assert.False(stack.IsDirty);
    }

    [Fact]
    public async Task Clear_KeepsDirtyDocumentDirty()
    {
        var stack = new UnifiedCommandStack();
        await stack.ExecuteAsync(Cmd("A"), Ct);

        stack.Clear();

        Assert.False(stack.CanUndo);
        Assert.True(stack.IsDirty);
        stack.MarkSaved();
        Assert.False(stack.IsDirty);
    }

    [Fact]
    public async Task Clear_WhileTransactionOpen_Throws()
    {
        var stack = new UnifiedCommandStack();
        await using var tx = stack.BeginTransaction("Batch");

        Assert.Throws<InvalidOperationException>(stack.Clear);
    }

    [Fact]
    public async Task StateChanged_IsRaisedForOperationsAndSavePointChanges()
    {
        var stack = new UnifiedCommandStack();
        var raised = 0;
        stack.StateChanged += (_, _) => raised++;

        await stack.ExecuteAsync(Cmd("A"), Ct);
        var afterExecute = raised;
        stack.MarkSaved();
        var afterSave = raised;

        Assert.True(afterExecute >= 1);
        Assert.Equal(afterExecute + 1, afterSave);
    }

    [Fact]
    public async Task IsBusy_IsTrueWhileACommandRuns()
    {
        var stack = new UnifiedCommandStack();
        bool? busyInside = null;
        var cmd = new DelegateCommand("Probe", CommandCategory.Structural, () => busyInside = stack.IsBusy, () => { });

        await stack.ExecuteAsync(cmd, Ct);

        Assert.True(busyInside);
        Assert.False(stack.IsBusy);
    }

    [Fact]
    public async Task ConcurrentExecute_IsSerialisedInCallOrder()
    {
        var stack = new UnifiedCommandStack();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<string>();
        var first = new DelegateCommand(
            "First",
            CommandCategory.Structural,
            async _ =>
            {
                lock (order)
                {
                    order.Add("first:start");
                }

                await gate.Task;
                lock (order)
                {
                    order.Add("first:end");
                }
            },
            _ => ValueTask.CompletedTask);
        var second = new DelegateCommand(
            "Second",
            CommandCategory.Structural,
            () =>
            {
                lock (order)
                {
                    order.Add("second");
                }
            },
            () => { });

        var t1 = stack.ExecuteAsync(first, Ct);
        var t2 = stack.ExecuteAsync(second, Ct);
        await Task.Delay(50, Ct);

        lock (order)
        {
            Assert.Equal(["first:start"], order);
        }

        Assert.True(stack.IsBusy);
        gate.SetResult();
        await Task.WhenAll(t1, t2);

        Assert.Equal(["first:start", "first:end", "second"], order);
        Assert.Equal(["Second", "First"], stack.GetUndoDescriptions());
    }

    [Fact]
    public async Task ConcurrentExecute_FromManyThreads_NeverOverlaps()
    {
        var stack = new UnifiedCommandStack();
        var active = 0;
        var maxActive = 0;

        DelegateCommand Make(int i) => new(
            $"Cmd {i}",
            CommandCategory.Raster,
            async _ =>
            {
                var now = Interlocked.Increment(ref active);
                InterlockedMax(ref maxActive, now);
                await Task.Delay(1);
                Interlocked.Decrement(ref active);
            },
            _ => ValueTask.CompletedTask);

        var tasks = Enumerable.Range(0, 32).Select(i => Task.Run(() => stack.ExecuteAsync(Make(i), Ct), Ct)).ToArray();
        await Task.WhenAll(tasks);

        Assert.Equal(1, maxActive);
        Assert.Equal(32, stack.UndoCount);
    }

    [Fact]
    public async Task UndoWaitsForRunningExecute()
    {
        var stack = new UnifiedCommandStack();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = new DelegateCommand("Slow", CommandCategory.Structural, async _ => await gate.Task, _ => ValueTask.CompletedTask);

        var executing = stack.ExecuteAsync(slow, Ct);
        var undoing = stack.UndoAsync(Ct);
        await Task.Delay(30, Ct);
        Assert.False(undoing.IsCompleted);

        gate.SetResult();
        await executing;

        Assert.True(await undoing);
        Assert.False(stack.CanUndo);
        Assert.True(stack.CanRedo);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        do
        {
            current = Volatile.Read(ref target);
            if (value <= current)
            {
                return;
            }
        }
        while (Interlocked.CompareExchange(ref target, value, current) != current);
    }
}
