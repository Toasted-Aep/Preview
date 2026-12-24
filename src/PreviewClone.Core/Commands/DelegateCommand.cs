namespace PreviewClone.Core.Commands;

/// <summary>A command built from execute/undo delegates (synchronous or asynchronous).</summary>
public sealed class DelegateCommand : DocumentCommand
{
    private readonly Func<CancellationToken, ValueTask> _execute;
    private readonly Func<CancellationToken, ValueTask> _undo;
    private readonly Func<IDocumentCommand, bool>? _tryMerge;

    /// <summary>Initializes a command from synchronous delegates.</summary>
    /// <param name="description">The user-facing description.</param>
    /// <param name="category">The edit category.</param>
    /// <param name="execute">Applies the edit.</param>
    /// <param name="undo">Reverts the edit.</param>
    /// <param name="tryMerge">Optional merge policy (see <see cref="IDocumentCommand.TryMergeWith"/>).</param>
    public DelegateCommand(string description, CommandCategory category, Action execute, Action undo, Func<IDocumentCommand, bool>? tryMerge = null)
        : base(description, category)
    {
        ArgumentNullException.ThrowIfNull(execute);
        ArgumentNullException.ThrowIfNull(undo);
        _execute = _ =>
        {
            execute();
            return ValueTask.CompletedTask;
        };
        _undo = _ =>
        {
            undo();
            return ValueTask.CompletedTask;
        };
        _tryMerge = tryMerge;
    }

    /// <summary>Initializes a command from asynchronous delegates.</summary>
    /// <param name="description">The user-facing description.</param>
    /// <param name="category">The edit category.</param>
    /// <param name="execute">Applies the edit.</param>
    /// <param name="undo">Reverts the edit.</param>
    /// <param name="tryMerge">Optional merge policy (see <see cref="IDocumentCommand.TryMergeWith"/>).</param>
    public DelegateCommand(
        string description,
        CommandCategory category,
        Func<CancellationToken, ValueTask> execute,
        Func<CancellationToken, ValueTask> undo,
        Func<IDocumentCommand, bool>? tryMerge = null)
        : base(description, category)
    {
        _execute = execute ?? throw new ArgumentNullException(nameof(execute));
        _undo = undo ?? throw new ArgumentNullException(nameof(undo));
        _tryMerge = tryMerge;
    }

    /// <inheritdoc />
    public override ValueTask ExecuteAsync(CancellationToken ct) => _execute(ct);

    /// <inheritdoc />
    public override ValueTask UndoAsync(CancellationToken ct) => _undo(ct);

    /// <inheritdoc />
    public override bool TryMergeWith(IDocumentCommand next) => _tryMerge?.Invoke(next) ?? false;
}
