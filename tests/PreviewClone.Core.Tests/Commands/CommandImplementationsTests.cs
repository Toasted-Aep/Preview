using PreviewClone.Core.Commands;
using static PreviewClone.Core.Tests.TestSupport;

namespace PreviewClone.Core.Tests.Commands;

public sealed class CompositeCommandTests
{
    private readonly List<string> _log = [];

    private RecordingCommand Cmd(string name, CommandCategory category = CommandCategory.Structural) => new(name, _log, category);

    [Fact]
    public async Task ExecutesInOrderAndUndoesInReverse()
    {
        var composite = new CompositeCommand("Batch", [Cmd("A"), Cmd("B"), Cmd("C")]);

        await composite.ExecuteAsync(Ct);
        await composite.UndoAsync(Ct);

        Assert.Equal(["exec:A", "exec:B", "exec:C", "undo:C", "undo:B", "undo:A"], _log);
        Assert.Equal(3, composite.Children.Count);
        Assert.False(composite.IsEmpty);
    }

    [Fact]
    public async Task ChildFailure_UndoesAlreadyExecutedChildrenAndRethrowsOriginal()
    {
        var c = Cmd("C");
        c.FailOnExecute = true;
        var composite = new CompositeCommand("Batch", [Cmd("A"), Cmd("B"), c, Cmd("D")]);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => composite.ExecuteAsync(Ct).AsTask());

        Assert.Equal("C failed to execute.", ex.Message);
        Assert.Equal(["exec:A", "exec:B", "fail-exec:C", "undo:B", "undo:A"], _log);
    }

    [Fact]
    public async Task FirstChildFailure_UndoesNothing()
    {
        var a = Cmd("A");
        a.FailOnExecute = true;
        var composite = new CompositeCommand("Batch", [a, Cmd("B")]);

        await Assert.ThrowsAsync<InvalidOperationException>(() => composite.ExecuteAsync(Ct).AsTask());

        Assert.Equal(["fail-exec:A"], _log);
    }

    [Fact]
    public async Task RollbackFailure_IsReportedTogetherWithOriginal()
    {
        var a = Cmd("A");
        var b = Cmd("B");
        b.FailOnExecute = true;
        var composite = new CompositeCommand("Batch", [a, b]);
        a.FailOnUndo = true;

        var ex = await Assert.ThrowsAsync<AggregateException>(() => composite.ExecuteAsync(Ct).AsTask());

        Assert.Equal(2, ex.InnerExceptions.Count);
        Assert.Equal("B failed to execute.", ex.InnerExceptions[0].Message);
        Assert.Equal("A failed to undo.", ex.InnerExceptions[1].Message);
    }

    [Fact]
    public async Task UndoFailure_ReExecutesChildrenAlreadyUndone()
    {
        var a = Cmd("A");
        var composite = new CompositeCommand("Batch", [a, Cmd("B"), Cmd("C")]);
        await composite.ExecuteAsync(Ct);
        a.FailOnUndo = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => composite.UndoAsync(Ct).AsTask());

        Assert.Equal(["undo:C", "undo:B", "fail-undo:A", "exec:B", "exec:C"], _log.Skip(3));
    }

    [Fact]
    public async Task FailingCompositeOnStack_RestoresStateAndIsNotPushed()
    {
        var stack = new UnifiedCommandStack();
        var b = Cmd("B");
        b.FailOnExecute = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => stack.ExecuteAsync(new CompositeCommand("Batch", [Cmd("A"), b]), Ct));

        Assert.False(stack.CanUndo);
        Assert.False(stack.IsDirty);
        Assert.Equal(["exec:A", "fail-exec:B", "undo:A"], _log);
    }

    [Fact]
    public void Category_IsInferredFromChildren()
    {
        Assert.Equal(CommandCategory.Raster, new CompositeCommand("x", [Cmd("A", CommandCategory.Raster), Cmd("B", CommandCategory.Raster)]).Category);
        Assert.Equal(CommandCategory.Structural, new CompositeCommand("x", [Cmd("A", CommandCategory.Raster), Cmd("B", CommandCategory.Vector)]).Category);
        Assert.Equal(CommandCategory.Color, new CompositeCommand("x", [Cmd("A", CommandCategory.Raster)], CommandCategory.Color).Category);
    }

    [Fact]
    public async Task EmptyComposite_IsNoOpWithStructuralCategory()
    {
        var composite = new CompositeCommand("Nothing", []);

        await composite.ExecuteAsync(Ct);
        await composite.UndoAsync(Ct);

        Assert.True(composite.IsEmpty);
        Assert.Equal(CommandCategory.Structural, composite.Category);
    }

    [Fact]
    public void NullChildren_AreRejected()
    {
        Assert.Throws<ArgumentNullException>(() => new CompositeCommand("x", null!));
        Assert.Throws<ArgumentException>(() => new CompositeCommand("x", [Cmd("A"), null!]));
    }

    [Fact]
    public void ChildrenAreSnapshotted()
    {
        var children = new List<IDocumentCommand> { Cmd("A") };
        var composite = new CompositeCommand("x", children);
        children.Add(Cmd("B"));

        Assert.Single(composite.Children);
    }
}

public sealed class PropertyChangeCommandTests
{
    private readonly ManualTimeProvider _clock = new();
    private int _value;

    private PropertyChangeCommand<int> Set(int newValue, string? key = "slider", CommandCategory category = CommandCategory.Color, TimeSpan? window = null)
        => new("Exposure", category, () => _value, v => _value = v, newValue, key, window, _clock);

    [Fact]
    public async Task ExecuteAppliesNewValueAndUndoRestoresOld()
    {
        _value = 5;
        var cmd = Set(9);

        await cmd.ExecuteAsync(Ct);
        Assert.Equal(9, _value);
        await cmd.UndoAsync(Ct);
        Assert.Equal(5, _value);
        Assert.Equal(5, cmd.OldValue);
        Assert.Equal(9, cmd.NewValue);
    }

    [Fact]
    public async Task ExplicitOldValueConstructor_UsesGivenValues()
    {
        var log = new List<int>();
        var cmd = new PropertyChangeCommand<int>("Set", CommandCategory.Metadata, log.Add, 1, 2);

        await cmd.ExecuteAsync(Ct);
        await cmd.UndoAsync(Ct);

        Assert.Equal([2, 1], log);
        Assert.Null(cmd.MergeKey);
        Assert.Equal(PropertyChangeCommand<int>.DefaultMergeWindow, cmd.MergeWindow);
    }

    [Fact]
    public void Merge_WithinWindowAndSameKey_TakesLatestValue()
    {
        var first = Set(1);
        _clock.Advance(TimeSpan.FromMilliseconds(200));
        var second = Set(2);

        Assert.True(first.TryMergeWith(second));
        Assert.Equal(2, first.NewValue);
        Assert.Equal(second.CreatedAt, first.LastMergedAt);
    }

    [Fact]
    public void Merge_WindowIsMeasuredFromTheLastMergedEdit()
    {
        var first = Set(1);
        for (var i = 2; i <= 5; i++)
        {
            _clock.Advance(TimeSpan.FromMilliseconds(500));
            Assert.True(first.TryMergeWith(Set(i)));
        }

        Assert.Equal(5, first.NewValue);
        Assert.Equal(TimeSpan.FromSeconds(2), first.LastMergedAt - first.CreatedAt);
    }

    [Fact]
    public void Merge_OutsideWindow_IsRefused()
    {
        var first = Set(1);
        _clock.Advance(TimeSpan.FromMilliseconds(751));

        Assert.False(first.TryMergeWith(Set(2)));
        Assert.Equal(1, first.NewValue);
    }

    [Fact]
    public void Merge_RequiresEqualNonNullKeySameCategoryAndType()
    {
        var first = Set(1);

        Assert.False(first.TryMergeWith(Set(2, key: "other")));
        Assert.False(first.TryMergeWith(Set(2, category: CommandCategory.Raster)));
        Assert.False(first.TryMergeWith(new PropertyChangeCommand<double>("Exposure", CommandCategory.Color, _ => { }, 0, 1, "slider", null, _clock)));
        Assert.False(first.TryMergeWith(first));
        Assert.False(Set(1, key: null).TryMergeWith(Set(2, key: null)));
    }

    [Fact]
    public void Merge_ZeroWindowOnlyMergesSimultaneousEdits()
    {
        var first = Set(1, window: TimeSpan.Zero);

        Assert.True(first.TryMergeWith(Set(2, window: TimeSpan.Zero)));
        _clock.Advance(TimeSpan.FromTicks(1));
        Assert.False(first.TryMergeWith(Set(3, window: TimeSpan.Zero)));
    }

    [Fact]
    public async Task SliderDragOnStack_IsOneUndoStepRestoringOriginalValue()
    {
        var stack = new UnifiedCommandStack();
        _value = 100;
        for (var v = 101; v <= 110; v++)
        {
            await stack.ExecuteAsync(Set(v), Ct);
            _clock.Advance(TimeSpan.FromMilliseconds(16));
        }

        Assert.Equal(110, _value);
        Assert.Equal(1, stack.UndoCount);

        await stack.UndoAsync(Ct);
        Assert.Equal(100, _value);
        await stack.RedoAsync(Ct);
        Assert.Equal(110, _value);
    }

    [Fact]
    public async Task PauseLongerThanWindow_StartsANewUndoStep()
    {
        var stack = new UnifiedCommandStack();
        await stack.ExecuteAsync(Set(1), Ct);
        _clock.Advance(TimeSpan.FromSeconds(2));
        await stack.ExecuteAsync(Set(2), Ct);

        Assert.Equal(2, stack.UndoCount);
        await stack.UndoAsync(Ct);
        Assert.Equal(1, _value);
    }

    [Fact]
    public void InvalidArguments_Throw()
    {
        Assert.Throws<ArgumentNullException>(() => new PropertyChangeCommand<int>("x", CommandCategory.Color, null!, 0, 1));
        Assert.Throws<ArgumentNullException>(() => new PropertyChangeCommand<int>("x", CommandCategory.Color, (Func<int>)null!, _ => { }, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => Set(1, window: TimeSpan.FromSeconds(-1)));
        Assert.Throws<ArgumentException>(() => new PropertyChangeCommand<int>("", CommandCategory.Color, _ => { }, 0, 1));
    }
}

public sealed class DelegateCommandTests
{
    [Fact]
    public async Task SyncDelegates_RunOnExecuteAndUndo()
    {
        var counter = new Counter();
        var cmd = counter.Add(3);

        await cmd.ExecuteAsync(Ct);
        Assert.Equal(3, counter.Value);
        await cmd.UndoAsync(Ct);
        Assert.Equal(0, counter.Value);
    }

    [Fact]
    public async Task AsyncDelegates_ReceiveTheCancellationToken()
    {
        using var cts = new CancellationTokenSource();
        CancellationToken seenExecute = default, seenUndo = default;
        var cmd = new DelegateCommand(
            "Async",
            CommandCategory.Raster,
            ct =>
            {
                seenExecute = ct;
                return ValueTask.CompletedTask;
            },
            ct =>
            {
                seenUndo = ct;
                return ValueTask.CompletedTask;
            });

        await cmd.ExecuteAsync(cts.Token);
        await cmd.UndoAsync(cts.Token);

        Assert.Equal(cts.Token, seenExecute);
        Assert.Equal(cts.Token, seenUndo);
    }

    [Fact]
    public void MergePolicy_DefaultsToNoMergeAndUsesDelegateWhenGiven()
    {
        var plain = new DelegateCommand("A", CommandCategory.Vector, () => { }, () => { });
        var merging = new DelegateCommand("B", CommandCategory.Vector, () => { }, () => { }, next => next.Category == CommandCategory.Vector);

        Assert.False(plain.TryMergeWith(merging));
        Assert.True(merging.TryMergeWith(plain));
    }

    [Fact]
    public void InterfaceDefault_TryMergeWithIsFalse()
    {
        IDocumentCommand cmd = new MinimalCommand();

        Assert.False(cmd.TryMergeWith(cmd));
    }

    [Fact]
    public void InvalidArguments_Throw()
    {
        Assert.Throws<ArgumentNullException>(() => new DelegateCommand("A", CommandCategory.Raster, null!, () => { }));
        Assert.Throws<ArgumentNullException>(() => new DelegateCommand("A", CommandCategory.Raster, () => { }, null!));
        Assert.Throws<ArgumentNullException>(() => new DelegateCommand("A", CommandCategory.Raster, null!, _ => ValueTask.CompletedTask));
        Assert.Throws<ArgumentException>(() => new DelegateCommand(" ", CommandCategory.Raster, () => { }, () => { }));
    }

    [Fact]
    public void ToString_IncludesDescriptionAndCategory()
    {
        var cmd = new DelegateCommand("Rotate Left", CommandCategory.Structural, () => { }, () => { });

        Assert.Equal("Rotate Left (Structural)", cmd.ToString());
        Assert.Equal("Rotate Left", cmd.Description);
        Assert.Equal(CommandCategory.Structural, cmd.Category);
    }

    private sealed class MinimalCommand : IDocumentCommand
    {
        public string Description => "Minimal";

        public CommandCategory Category => CommandCategory.Selection;

        public ValueTask ExecuteAsync(CancellationToken ct) => ValueTask.CompletedTask;

        public ValueTask UndoAsync(CancellationToken ct) => ValueTask.CompletedTask;
    }
}
