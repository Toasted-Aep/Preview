using PreviewClone.Core.Commands;
using PreviewClone.Core.Documents;
using static PreviewClone.Core.Tests.TestSupport;

namespace PreviewClone.Core.Tests.Commands;

public sealed class FrameScopedCommandTests
{
    private readonly ImageViewState _view = new();
    private readonly Dictionary<int, int> _valueByFrame = [];

    private IDocumentCommand Set(int frame, int value, object? mergeKey = null)
        => new PropertyChangeCommand<int>(
            "Edit",
            CommandCategory.Vector,
            () => _valueByFrame.GetValueOrDefault(frame),
            v => _valueByFrame[frame] = v,
            value,
            mergeKey,
            TimeSpan.FromHours(1));

    [Fact]
    public async Task FirstExecution_KeepsTheActiveFrame()
    {
        var stack = new UnifiedCommandStack();
        _view.ActiveIndex = 2;

        await stack.ExecuteAsync(new FrameScopedCommand(Set(1, 5), _view, 1), Ct);

        Assert.Equal(2, _view.ActiveIndex);
        Assert.Equal(5, _valueByFrame[1]);
    }

    [Fact]
    public async Task UndoAndRedo_SwitchToTheEditedFrame()
    {
        var stack = new UnifiedCommandStack();
        _view.ActiveIndex = 1;
        await stack.ExecuteAsync(new FrameScopedCommand(Set(1, 10), _view, 1), Ct);
        _view.ActiveIndex = 3;
        await stack.ExecuteAsync(new FrameScopedCommand(Set(3, 30), _view, 3), Ct);
        _view.ActiveIndex = 0;

        Assert.True(await stack.UndoAsync(Ct));
        Assert.Equal(3, _view.ActiveIndex);
        Assert.Equal(0, _valueByFrame[3]);

        Assert.True(await stack.UndoAsync(Ct));
        Assert.Equal(1, _view.ActiveIndex);
        Assert.Equal(0, _valueByFrame[1]);

        _view.ActiveIndex = 2;
        Assert.True(await stack.RedoAsync(Ct));
        Assert.Equal(1, _view.ActiveIndex);
        Assert.Equal(10, _valueByFrame[1]);

        Assert.True(await stack.RedoAsync(Ct));
        Assert.Equal(3, _view.ActiveIndex);
        Assert.Equal(30, _valueByFrame[3]);
    }

    [Fact]
    public async Task Undo_OnTheActiveFrame_RaisesNoActiveIndexChange()
    {
        var stack = new UnifiedCommandStack();
        _view.ActiveIndex = 1;
        await stack.ExecuteAsync(new FrameScopedCommand(Set(1, 10), _view, 1), Ct);
        var changes = 0;
        _view.PropertyChanged += (_, e) => changes += e.PropertyName == nameof(DocumentViewState.ActiveIndex) ? 1 : 0;

        await stack.UndoAsync(Ct);

        Assert.Equal(0, changes);
    }

    [Fact]
    public async Task Merge_DelegatesOnlyForTheSameFrameAndViewState()
    {
        var stack = new UnifiedCommandStack();
        var key = new object();
        await stack.ExecuteAsync(new FrameScopedCommand(Set(1, 1, key), _view, 1), Ct);
        await stack.ExecuteAsync(new FrameScopedCommand(Set(1, 2, key), _view, 1), Ct);
        Assert.True(await stack.UndoAsync(Ct));
        Assert.False(stack.CanUndo); // the two edits of frame 1 merged into one step
        Assert.Equal(0, _valueByFrame[1]);

        var a = new FrameScopedCommand(Set(1, 1, key), _view, 1);
        Assert.False(a.TryMergeWith(new FrameScopedCommand(Set(1, 2, key), _view, 2)));
        Assert.False(a.TryMergeWith(new FrameScopedCommand(Set(1, 2, key), new ImageViewState(), 1)));
        Assert.False(a.TryMergeWith(Set(1, 2, key)));
    }

    [Fact]
    public void Members_ComeFromTheInnerCommand()
    {
        var inner = new DelegateCommand("Draw Rectangle", CommandCategory.Vector, () => { }, () => { });
        var scoped = new FrameScopedCommand(new FrameScopedCommand(inner, _view, 2), _view, 2);

        Assert.Equal("Draw Rectangle", scoped.Description);
        Assert.Equal(CommandCategory.Vector, scoped.Category);
        Assert.Same(inner, FrameScopedCommand.Unwrap(scoped));
        Assert.Same(inner, FrameScopedCommand.Unwrap(inner));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FrameScopedCommand(inner, _view, -1));
        Assert.Throws<ArgumentNullException>(() => new FrameScopedCommand(null!, _view, 0));
        Assert.Throws<ArgumentNullException>(() => new FrameScopedCommand(inner, null!, 0));
    }

    [Fact]
    public async Task FailedFirstExecution_IsNotRecordedAndDoesNotSwitchFrames()
    {
        var stack = new UnifiedCommandStack();
        _view.ActiveIndex = 0;
        var failing = new DelegateCommand("Boom", CommandCategory.Vector, () => throw new InvalidOperationException("boom"), () => { });

        await Assert.ThrowsAsync<InvalidOperationException>(() => stack.ExecuteAsync(new FrameScopedCommand(failing, _view, 3), Ct));

        Assert.False(stack.CanUndo);
        Assert.Equal(0, _view.ActiveIndex);
    }
}
