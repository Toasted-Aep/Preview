using PreviewClone.Core.Commands;
using static PreviewClone.Core.Tests.TestSupport;

namespace PreviewClone.Core.Tests.Commands;

public sealed class CommandTransactionTests
{
    private readonly List<string> _log = [];

    private RecordingCommand Cmd(string name) => new(name, _log);

    [Fact]
    public async Task Commit_RecordsAllCommandsAsOneUndoStep()
    {
        var stack = new UnifiedCommandStack();
        var tx = stack.BeginTransaction("Crop Pages");
        await stack.ExecuteAsync(Cmd("A"), Ct);
        await tx.ExecuteAsync(Cmd("B"), Ct);
        await stack.ExecuteAsync(Cmd("C"), Ct);

        await tx.CommitAsync(Ct);

        Assert.True(tx.IsCommitted);
        Assert.False(stack.IsInTransaction);
        Assert.Equal(1, stack.UndoCount);
        Assert.Equal("Crop Pages", stack.UndoDescription);

        await stack.UndoAsync(Ct);
        Assert.Equal(["exec:A", "exec:B", "exec:C", "undo:C", "undo:B", "undo:A"], _log);
        await stack.RedoAsync(Ct);
        Assert.Equal(["exec:A", "exec:B", "exec:C"], _log.Skip(6));
    }

    [Fact]
    public async Task Commit_OfEmptyTransaction_PushesNothing()
    {
        var stack = new UnifiedCommandStack();
        var tx = stack.BeginTransaction("Nothing");

        await tx.CommitAsync(Ct);

        Assert.False(stack.CanUndo);
        Assert.False(stack.IsDirty);
    }

    [Fact]
    public async Task Commit_ClearsRedoHistory()
    {
        var stack = new UnifiedCommandStack();
        await stack.ExecuteAsync(Cmd("A"), Ct);
        await stack.UndoAsync(Ct);

        var tx = stack.BeginTransaction("Batch");
        await stack.ExecuteAsync(Cmd("B"), Ct);
        await tx.CommitAsync(Ct);

        Assert.False(stack.CanRedo);
    }

    [Fact]
    public async Task Rollback_UndoesExecutedCommandsInReverseAndPushesNothing()
    {
        var stack = new UnifiedCommandStack();
        var tx = stack.BeginTransaction("Batch");
        await stack.ExecuteAsync(Cmd("A"), Ct);
        await stack.ExecuteAsync(Cmd("B"), Ct);

        await tx.RollbackAsync(Ct);

        Assert.True(tx.IsRolledBack);
        Assert.Equal(["exec:A", "exec:B", "undo:B", "undo:A"], _log);
        Assert.False(stack.CanUndo);
        Assert.False(stack.IsDirty);
        Assert.False(stack.IsInTransaction);
    }

    [Fact]
    public async Task Rollback_KeepsRedoHistory()
    {
        var stack = new UnifiedCommandStack();
        await stack.ExecuteAsync(Cmd("A"), Ct);
        await stack.UndoAsync(Ct);

        var tx = stack.BeginTransaction("Batch");
        await stack.ExecuteAsync(Cmd("B"), Ct);
        await tx.RollbackAsync(Ct);

        Assert.True(stack.CanRedo);
        Assert.Equal("A", stack.RedoDescription);
    }

    [Fact]
    public async Task Dispose_WithoutCommit_RollsBack()
    {
        var stack = new UnifiedCommandStack();
        CommandTransaction captured;
        await using (var tx = stack.BeginTransaction("Batch"))
        {
            captured = tx;
            await stack.ExecuteAsync(Cmd("A"), Ct);
        }

        Assert.True(captured.IsRolledBack);
        Assert.Equal(["exec:A", "undo:A"], _log);
        Assert.False(stack.CanUndo);
    }

    [Fact]
    public async Task Dispose_AfterCommit_DoesNothing()
    {
        var stack = new UnifiedCommandStack();
        await using (var tx = stack.BeginTransaction("Batch"))
        {
            await stack.ExecuteAsync(Cmd("A"), Ct);
            await tx.CommitAsync(Ct);
        }

        Assert.Equal(["exec:A"], _log);
        Assert.Equal(1, stack.UndoCount);
    }

    [Fact]
    public async Task OpenTransaction_BlocksUndoRedoAndMakesDocumentDirty()
    {
        var stack = new UnifiedCommandStack();
        await stack.ExecuteAsync(Cmd("A"), Ct);
        stack.MarkSaved();
        var tx = stack.BeginTransaction("Batch");
        await stack.ExecuteAsync(Cmd("B"), Ct);

        Assert.True(stack.IsInTransaction);
        Assert.True(stack.IsDirty);
        Assert.False(stack.CanUndo);
        Assert.False(await stack.UndoAsync(Ct));
        Assert.False(await stack.RedoAsync(Ct));

        await tx.RollbackAsync(Ct);
        Assert.False(stack.IsDirty);
        Assert.True(stack.CanUndo);
    }

    [Fact]
    public async Task NestedCommit_FlattensIntoOutermost()
    {
        var stack = new UnifiedCommandStack();
        var outer = stack.BeginTransaction("Outer");
        await stack.ExecuteAsync(Cmd("A"), Ct);
        var inner = stack.BeginTransaction("Inner");
        Assert.False(inner.IsOutermost);
        Assert.Equal(1, inner.Depth);
        await stack.ExecuteAsync(Cmd("B"), Ct);
        await stack.ExecuteAsync(Cmd("C"), Ct);
        await inner.CommitAsync(Ct);

        Assert.False(stack.CanUndo);
        Assert.True(stack.IsInTransaction);

        await stack.ExecuteAsync(Cmd("D"), Ct);
        await outer.CommitAsync(Ct);

        Assert.Equal(1, stack.UndoCount);
        Assert.Equal("Outer", stack.UndoDescription);
        await stack.UndoAsync(Ct);
        Assert.Equal(["undo:D", "undo:C", "undo:B", "undo:A"], _log.Skip(4));
    }

    [Fact]
    public async Task NestedRollback_RevertsOnlyCommandsSinceItBegan()
    {
        var stack = new UnifiedCommandStack();
        var outer = stack.BeginTransaction("Outer");
        await stack.ExecuteAsync(Cmd("A"), Ct);
        var inner = stack.BeginTransaction("Inner");
        await stack.ExecuteAsync(Cmd("B"), Ct);
        await inner.RollbackAsync(Ct);
        await stack.ExecuteAsync(Cmd("C"), Ct);
        await outer.CommitAsync(Ct);

        Assert.Equal(["exec:A", "exec:B", "undo:B", "exec:C"], _log);
        await stack.UndoAsync(Ct);
        Assert.Equal(["undo:C", "undo:A"], _log.Skip(4));
    }

    [Fact]
    public async Task OuterRollback_ClosesNestedTransactions()
    {
        var stack = new UnifiedCommandStack();
        var outer = stack.BeginTransaction("Outer");
        await stack.ExecuteAsync(Cmd("A"), Ct);
        var inner = stack.BeginTransaction("Inner");
        await stack.ExecuteAsync(Cmd("B"), Ct);

        await outer.RollbackAsync(Ct);

        Assert.True(inner.IsRolledBack);
        Assert.True(outer.IsRolledBack);
        Assert.False(stack.IsInTransaction);
        Assert.Equal(["exec:A", "exec:B", "undo:B", "undo:A"], _log);
    }

    [Fact]
    public async Task CommittingOuterWhileInnerOpen_Throws()
    {
        var stack = new UnifiedCommandStack();
        var outer = stack.BeginTransaction("Outer");
        var inner = stack.BeginTransaction("Inner");

        await Assert.ThrowsAsync<InvalidOperationException>(() => outer.CommitAsync(Ct));

        Assert.False(outer.IsCompleted);
        await inner.CommitAsync(Ct);
        await outer.CommitAsync(Ct);
        Assert.False(stack.IsInTransaction);
    }

    [Fact]
    public async Task CommitTwice_Throws()
    {
        var stack = new UnifiedCommandStack();
        var tx = stack.BeginTransaction("Batch");
        await tx.CommitAsync(Ct);

        await Assert.ThrowsAsync<InvalidOperationException>(() => tx.CommitAsync(Ct));
    }

    [Fact]
    public async Task RollbackAfterCommit_IsNoOp()
    {
        var stack = new UnifiedCommandStack();
        var tx = stack.BeginTransaction("Batch");
        await stack.ExecuteAsync(Cmd("A"), Ct);
        await tx.CommitAsync(Ct);

        await tx.RollbackAsync(Ct);

        Assert.True(tx.IsCommitted);
        Assert.Equal(["exec:A"], _log);
        Assert.True(stack.CanUndo);
    }

    [Fact]
    public async Task ExecuteThroughCompletedTransaction_Throws()
    {
        var stack = new UnifiedCommandStack();
        var tx = stack.BeginTransaction("Batch");
        await tx.CommitAsync(Ct);

        Assert.Throws<InvalidOperationException>(() => { _ = tx.ExecuteAsync(Cmd("A"), Ct); });
    }

    [Fact]
    public async Task FailingCommandInsideTransaction_IsNotRecorded()
    {
        var stack = new UnifiedCommandStack();
        var tx = stack.BeginTransaction("Batch");
        await stack.ExecuteAsync(Cmd("A"), Ct);
        var failing = Cmd("B");
        failing.FailOnExecute = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => stack.ExecuteAsync(failing, Ct));
        await tx.RollbackAsync(Ct);

        Assert.Equal(["exec:A", "fail-exec:B", "undo:A"], _log);
    }

    [Fact]
    public async Task RollbackWithFailingUndo_ThrowsAggregateButClosesTransaction()
    {
        var stack = new UnifiedCommandStack();
        var tx = stack.BeginTransaction("Batch");
        var a = Cmd("A");
        var b = Cmd("B");
        await stack.ExecuteAsync(a, Ct);
        await stack.ExecuteAsync(b, Ct);
        b.FailOnUndo = true;

        var ex = await Assert.ThrowsAsync<AggregateException>(() => tx.RollbackAsync(Ct));

        Assert.Single(ex.InnerExceptions);
        Assert.Equal(1, a.UndoCount);
        Assert.True(tx.IsRolledBack);
        Assert.False(stack.IsInTransaction);
    }

    [Fact]
    public async Task MergeableCommandsInsideTransaction_Coalesce()
    {
        var stack = new UnifiedCommandStack();
        var clock = new ManualTimeProvider();
        var value = 0;
        var tx = stack.BeginTransaction("Drag");
        for (var i = 1; i <= 3; i++)
        {
            await stack.ExecuteAsync(new PropertyChangeCommand<int>("Move", CommandCategory.Vector, () => value, v => value = v, i * 10, "move", timeProvider: clock), Ct);
            clock.Advance(TimeSpan.FromMilliseconds(100));
        }

        await tx.CommitAsync(Ct);
        Assert.Equal(30, value);

        await stack.UndoAsync(Ct);
        Assert.Equal(0, value);
    }

    [Fact]
    public void BeginTransaction_RequiresDescription()
    {
        var stack = new UnifiedCommandStack();

        Assert.Throws<ArgumentException>(() => stack.BeginTransaction(" "));
    }

    [Fact]
    public async Task Transaction_ExposesDescriptionAndCategory()
    {
        var stack = new UnifiedCommandStack();
        await using var tx = stack.BeginTransaction("Adjust Color", CommandCategory.Color);

        Assert.Equal("Adjust Color", tx.Description);
        Assert.Equal(CommandCategory.Color, tx.Category);
        Assert.True(tx.IsOutermost);
        Assert.False(tx.IsCompleted);
    }
}
