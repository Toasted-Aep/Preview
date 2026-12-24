namespace PreviewClone.Core.Commands;

/// <summary>
/// A group of commands recorded as one undo step. Obtain one from
/// <see cref="UnifiedCommandStack.BeginTransaction(string, CommandCategory?)"/>; commands executed on the stack while it
/// is open are part of it. Disposing an uncompleted transaction rolls it back.
/// </summary>
/// <example>
/// <code>
/// await using var tx = doc.UndoStack.BeginTransaction("Crop Pages");
/// await doc.UndoStack.ExecuteAsync(first);
/// await doc.UndoStack.ExecuteAsync(second);
/// await tx.CommitAsync();
/// </code>
/// </example>
public sealed class CommandTransaction : IAsyncDisposable
{
    private readonly UnifiedCommandStack _owner;
    private int _state; // 0 = open, 1 = committed, 2 = rolled back

    internal CommandTransaction(UnifiedCommandStack owner, string description, CommandCategory? category, int depth, int startIndex)
    {
        _owner = owner;
        Description = description;
        Category = category;
        Depth = depth;
        StartIndex = startIndex;
    }

    /// <summary>Gets the description of the resulting undo step.</summary>
    public string Description { get; }

    /// <summary>Gets the category of the resulting undo step, or <see langword="null"/> to infer it.</summary>
    public CommandCategory? Category { get; }

    /// <summary>Gets the nesting depth (0 for the outermost transaction).</summary>
    public int Depth { get; }

    /// <summary>Gets a value indicating whether this is the outermost transaction.</summary>
    public bool IsOutermost => Depth == 0;

    /// <summary>Gets a value indicating whether the transaction was committed or rolled back.</summary>
    public bool IsCompleted => Volatile.Read(ref _state) != 0;

    /// <summary>Gets a value indicating whether the transaction was committed.</summary>
    public bool IsCommitted => Volatile.Read(ref _state) == 1;

    /// <summary>Gets a value indicating whether the transaction was rolled back.</summary>
    public bool IsRolledBack => Volatile.Read(ref _state) == 2;

    /// <summary>Gets the position in the stack's transaction buffer where this transaction's commands start.</summary>
    internal int StartIndex { get; }

    /// <summary>Executes a command as part of this transaction (same as calling the stack directly).</summary>
    /// <param name="command">The command.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when the command has executed.</returns>
    /// <exception cref="InvalidOperationException">The transaction has completed.</exception>
    public Task ExecuteAsync(IDocumentCommand command, CancellationToken ct = default)
    {
        if (IsCompleted)
        {
            throw new InvalidOperationException("The transaction has already completed.");
        }

        return _owner.ExecuteAsync(command, ct);
    }

    /// <summary>
    /// Commits the transaction. The outermost commit pushes all recorded commands as one undo step (nothing when empty);
    /// a nested commit hands its commands to the enclosing transaction.
    /// </summary>
    /// <param name="ct">Cancellation token (observed while waiting for the stack).</param>
    /// <returns>A task that completes when the transaction is committed.</returns>
    /// <exception cref="InvalidOperationException">The transaction has completed or a nested transaction is still open.</exception>
    public Task CommitAsync(CancellationToken ct = default) => _owner.CommitTransactionAsync(this, ct);

    /// <summary>
    /// Undoes the commands executed since this transaction began (in reverse order) and closes it together with any
    /// transaction nested in it. Does nothing when already completed.
    /// </summary>
    /// <param name="ct">Cancellation token (observed while waiting for the stack only).</param>
    /// <returns>A task that completes when the transaction is rolled back.</returns>
    public Task RollbackAsync(CancellationToken ct = default) => _owner.RollbackTransactionAsync(this, ct);

    /// <summary>Rolls the transaction back when it has not completed.</summary>
    /// <returns>A task that completes when the transaction is closed.</returns>
    public async ValueTask DisposeAsync()
    {
        if (!IsCompleted)
        {
            await RollbackAsync(CancellationToken.None);
        }
    }

    internal void MarkCompleted(bool committed) => Volatile.Write(ref _state, committed ? 1 : 2);
}
