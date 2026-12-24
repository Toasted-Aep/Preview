using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Commands;

/// <summary>
/// Ties an edit of one frame of a multi-frame image (a GIF frame, a TIFF page, an icon size) to that frame on the
/// document's <see cref="UnifiedCommandStack"/>: every undo and every redo first makes the frame active
/// (<see cref="DocumentViewState.ActiveIndex"/>), so undoing a markup change made on another frame switches the canvas to
/// that frame and the user sees what is reverted. The first execution never changes the active frame (the edit is made on
/// the frame being shown).
/// </summary>
/// <remarks>
/// Commands undo in stack order, so the frame index recorded at creation is valid whenever this command is undone or
/// redone: a later frame reorder or deletion is itself undone first. Merging delegates to the inner command when both
/// commands target the same frame of the same view state, so a continuous drag stays one undo step.
/// </remarks>
public sealed class FrameScopedCommand : IDocumentCommand
{
    private bool _executed;

    /// <summary>Initializes a new instance of the <see cref="FrameScopedCommand"/> class.</summary>
    /// <param name="inner">The edit of the frame.</param>
    /// <param name="viewState">The view state of the document whose frame is edited.</param>
    /// <param name="frameIndex">The index of the edited frame.</param>
    /// <exception cref="ArgumentNullException"><paramref name="inner"/> or <paramref name="viewState"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="frameIndex"/> is negative.</exception>
    public FrameScopedCommand(IDocumentCommand inner, DocumentViewState viewState, int frameIndex)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(viewState);
        ArgumentOutOfRangeException.ThrowIfNegative(frameIndex);
        Inner = inner;
        ViewState = viewState;
        FrameIndex = frameIndex;
    }

    /// <summary>Gets the wrapped edit.</summary>
    public IDocumentCommand Inner { get; }

    /// <summary>Gets the view state whose <see cref="DocumentViewState.ActiveIndex"/> follows undo and redo.</summary>
    public DocumentViewState ViewState { get; }

    /// <summary>Gets the index of the edited frame.</summary>
    public int FrameIndex { get; }

    /// <inheritdoc />
    public string Description => Inner.Description;

    /// <inheritdoc />
    public CommandCategory Category => Inner.Category;

    /// <summary>Returns the innermost command of a chain of <see cref="FrameScopedCommand"/>s.</summary>
    /// <param name="command">The command.</param>
    /// <returns>The first command in the chain that is not a <see cref="FrameScopedCommand"/>.</returns>
    public static IDocumentCommand Unwrap(IDocumentCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        while (command is FrameScopedCommand scoped)
        {
            command = scoped.Inner;
        }

        return command;
    }

    /// <inheritdoc />
    public async ValueTask ExecuteAsync(CancellationToken ct)
    {
        if (_executed)
        {
            Activate();
        }

        await Inner.ExecuteAsync(ct);
        _executed = true;
    }

    /// <inheritdoc />
    public async ValueTask UndoAsync(CancellationToken ct)
    {
        Activate();
        await Inner.UndoAsync(ct);
    }

    /// <inheritdoc />
    public bool TryMergeWith(IDocumentCommand next)
        => next is FrameScopedCommand other
           && other.FrameIndex == FrameIndex
           && ReferenceEquals(other.ViewState, ViewState)
           && Inner.TryMergeWith(other.Inner);

    private void Activate()
    {
        if (ViewState.ActiveIndex != FrameIndex)
        {
            ViewState.ActiveIndex = FrameIndex;
        }
    }
}
