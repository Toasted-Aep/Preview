namespace PreviewClone.Core.Commands;

/// <summary>
/// An undoable document edit. <see cref="ExecuteAsync"/> is called for the first execution and for every redo;
/// <see cref="UndoAsync"/> must restore the exact state that preceded the matching execution.
/// </summary>
public interface IDocumentCommand
{
    /// <summary>Gets the user-facing description ("Rotate Left", "Delete Pages", ...), shown as "Undo {Description}".</summary>
    string Description { get; }

    /// <summary>Gets the edit category.</summary>
    CommandCategory Category { get; }

    /// <summary>Applies the edit (first execution or redo).</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when the edit is applied.</returns>
    ValueTask ExecuteAsync(CancellationToken ct);

    /// <summary>Reverts the edit.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when the edit is reverted.</returns>
    ValueTask UndoAsync(CancellationToken ct);

    /// <summary>
    /// Tries to absorb <paramref name="next"/> (an already executed command) into this command so that continuous edits
    /// (slider drags, handle drags) become one undo step. On success this command's undo must revert both edits.
    /// </summary>
    /// <param name="next">The command executed right after this one.</param>
    /// <returns><see langword="true"/> when <paramref name="next"/> was merged and must not be pushed.</returns>
    bool TryMergeWith(IDocumentCommand next) => false;
}
