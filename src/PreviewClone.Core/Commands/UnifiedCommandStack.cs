using System.Globalization;

namespace PreviewClone.Core.Commands;

/// <summary>
/// The per-document undo/redo timeline shared by structural, raster, colour, vector and 3D edits (SPEC §10).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>All operations (<see cref="ExecuteAsync"/>, <see cref="UndoAsync"/>, <see cref="RedoAsync"/>, transaction
/// commit/rollback) are serialised by a <see cref="SemaphoreSlim"/>; concurrent callers wait their turn.</item>
/// <item>A command that throws while executing is <b>not</b> pushed and the redo history is left intact. A command that
/// throws while undoing (redoing) stays on the undo (redo) stack.</item>
/// <item>Executing a new command clears the redo history and first offers the command to the top entry's
/// <see cref="IDocumentCommand.TryMergeWith"/> — unless the top entry is the save point or the user has just undone
/// something (both break merge chains).</item>
/// <item>When the history exceeds <see cref="Capacity"/> the oldest entry is dropped; if that makes the save point
/// unreachable the document stays dirty until the next <see cref="MarkSaved()"/>.</item>
/// <item>Continuations are not forced off the caller's synchronization context: commands run on the thread that
/// called the stack (the UI thread for UI-bound models).</item>
/// </list>
/// </remarks>
public sealed class UnifiedCommandStack
{
    /// <summary>The default capacity (number of undo steps kept).</summary>
    public const int DefaultCapacity = 200;

    private const long UnreachableSerial = -1;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _sync = new();
    private readonly List<Entry> _undo = [];
    private readonly List<Entry> _redo = [];
    private readonly List<IDocumentCommand> _transactionBuffer = [];
    private readonly List<CommandTransaction> _openTransactions = [];
    private int _capacity;
    private long _nextSerial;
    private long _baseSerial;
    private long _savedSerial;
    private bool _isBusy;

    /// <summary>Initializes an empty, clean stack.</summary>
    /// <param name="capacity">The maximum number of undo steps (≥ 1).</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="capacity"/> is less than 1.</exception>
    public UnifiedCommandStack(int capacity = DefaultCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _capacity = capacity;
        _baseSerial = NextSerial();
        _savedSerial = _baseSerial;
    }

    /// <summary>
    /// Raised after the observable state changed (an operation started or finished, save point moved, history cleared).
    /// Raised on the thread that performed the operation, outside the stack's lock.
    /// </summary>
    public event EventHandler? StateChanged;

    /// <summary>
    /// Gets or sets the maximum number of undo steps. Lowering it drops the oldest entries (and the furthest redo
    /// entries) immediately.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than 1.</exception>
    public int Capacity
    {
        get
        {
            lock (_sync)
            {
                return _capacity;
            }
        }

        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            lock (_sync)
            {
                _capacity = value;
                while (_undo.Count + _redo.Count > _capacity && _redo.Count > 0)
                {
                    _redo.RemoveAt(0);
                }

                TrimUndoToCapacity();
            }

            RaiseStateChanged();
        }
    }

    /// <summary>Gets a value indicating whether <see cref="UndoAsync"/> would undo something.</summary>
    public bool CanUndo
    {
        get
        {
            lock (_sync)
            {
                return _undo.Count > 0 && _openTransactions.Count == 0;
            }
        }
    }

    /// <summary>Gets a value indicating whether <see cref="RedoAsync"/> would redo something.</summary>
    public bool CanRedo
    {
        get
        {
            lock (_sync)
            {
                return _redo.Count > 0 && _openTransactions.Count == 0;
            }
        }
    }

    /// <summary>Gets the description of the command <see cref="UndoAsync"/> would undo, or <see langword="null"/>.</summary>
    public string? UndoDescription
    {
        get
        {
            lock (_sync)
            {
                return _undo.Count > 0 ? _undo[^1].Command.Description : null;
            }
        }
    }

    /// <summary>Gets the description of the command <see cref="RedoAsync"/> would redo, or <see langword="null"/>.</summary>
    public string? RedoDescription
    {
        get
        {
            lock (_sync)
            {
                return _redo.Count > 0 ? _redo[^1].Command.Description : null;
            }
        }
    }

    /// <summary>Gets the number of undo steps.</summary>
    public int UndoCount
    {
        get
        {
            lock (_sync)
            {
                return _undo.Count;
            }
        }
    }

    /// <summary>Gets the number of redo steps.</summary>
    public int RedoCount
    {
        get
        {
            lock (_sync)
            {
                return _redo.Count;
            }
        }
    }

    /// <summary>
    /// Gets a value indicating whether the document differs from the save point (including uncommitted commands of an
    /// open transaction).
    /// </summary>
    public bool IsDirty
    {
        get
        {
            lock (_sync)
            {
                return _transactionBuffer.Count > 0 || CurrentSerial != _savedSerial;
            }
        }
    }

    /// <summary>Gets a value indicating whether an operation is running.</summary>
    public bool IsBusy
    {
        get
        {
            lock (_sync)
            {
                return _isBusy;
            }
        }
    }

    /// <summary>Gets a value indicating whether a transaction is open.</summary>
    public bool IsInTransaction
    {
        get
        {
            lock (_sync)
            {
                return _openTransactions.Count > 0;
            }
        }
    }

    private long CurrentSerial => _undo.Count > 0 ? _undo[^1].Serial : _baseSerial;

    /// <summary>Returns the undo descriptions, most recent first.</summary>
    /// <returns>The descriptions.</returns>
    public IReadOnlyList<string> GetUndoDescriptions()
    {
        lock (_sync)
        {
            return _undo.Select(e => e.Command.Description).Reverse().ToArray();
        }
    }

    /// <summary>Returns the redo descriptions, next redo first.</summary>
    /// <returns>The descriptions.</returns>
    public IReadOnlyList<string> GetRedoDescriptions()
    {
        lock (_sync)
        {
            return _redo.Select(e => e.Command.Description).Reverse().ToArray();
        }
    }

    /// <summary>Waits until every operation that was requested before this call has ended (<see cref="IsBusy"/>).</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when they have ended; it does not fail when one of them does.</returns>
    public async Task WhenIdleAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        _gate.Release();
    }

    /// <summary>
    /// Executes <paramref name="command"/> and records it (on the undo stack, or in the open transaction). A command that
    /// throws is not recorded and the redo history is kept.
    /// </summary>
    /// <param name="command">The command.</param>
    /// <param name="ct">Cancellation token (observed while waiting and passed to the command).</param>
    /// <returns>A task that completes when the command has executed and been recorded.</returns>
    public async Task ExecuteAsync(IDocumentCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        await EnterAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            CommandTransaction? target;
            lock (_sync)
            {
                target = _openTransactions.Count > 0 ? _openTransactions[^1] : null;
            }

            await command.ExecuteAsync(ct);

            lock (_sync)
            {
                if (target is not null && !target.IsCompleted)
                {
                    var innermost = _openTransactions[^1];
                    if (!(_transactionBuffer.Count > innermost.StartIndex && _transactionBuffer[^1].TryMergeWith(command)))
                    {
                        _transactionBuffer.Add(command);
                    }
                }
                else
                {
                    PushCore(command, allowMerge: true);
                }
            }
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>Undoes the most recent command. Does nothing while a transaction is open.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><see langword="true"/> when a command was undone.</returns>
    public async Task<bool> UndoAsync(CancellationToken ct = default)
    {
        await EnterAsync(ct);
        try
        {
            Entry entry;
            lock (_sync)
            {
                if (_openTransactions.Count > 0 || _undo.Count == 0)
                {
                    return false;
                }

                entry = _undo[^1];
            }

            await entry.Command.UndoAsync(ct);
            lock (_sync)
            {
                _undo.RemoveAt(_undo.Count - 1);
                _redo.Add(entry);
            }

            return true;
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>Redoes the most recently undone command. Does nothing while a transaction is open.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><see langword="true"/> when a command was redone.</returns>
    public async Task<bool> RedoAsync(CancellationToken ct = default)
    {
        await EnterAsync(ct);
        try
        {
            Entry entry;
            lock (_sync)
            {
                if (_openTransactions.Count > 0 || _redo.Count == 0)
                {
                    return false;
                }

                entry = _redo[^1];
            }

            await entry.Command.ExecuteAsync(ct);
            lock (_sync)
            {
                _redo.RemoveAt(_redo.Count - 1);
                _undo.Add(entry);
            }

            return true;
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>Returns a token identifying the current document state (capture before an asynchronous save).</summary>
    /// <returns>The save point token.</returns>
    public SavePoint GetCurrentSavePoint()
    {
        lock (_sync)
        {
            return new SavePoint(CurrentSerial);
        }
    }

    /// <summary>Marks the current state as saved.</summary>
    public void MarkSaved()
    {
        lock (_sync)
        {
            _savedSerial = CurrentSerial;
        }

        RaiseStateChanged();
    }

    /// <summary>
    /// Marks the state identified by <paramref name="savePoint"/> as saved. Use the token captured before an asynchronous
    /// save so that edits made while the file was being written keep the document dirty.
    /// </summary>
    /// <param name="savePoint">The token returned by <see cref="GetCurrentSavePoint"/>.</param>
    public void MarkSaved(SavePoint savePoint)
    {
        lock (_sync)
        {
            _savedSerial = savePoint.Serial;
        }

        RaiseStateChanged();
    }

    /// <summary>Makes the save point unreachable, so the document is dirty until saved (e.g. new from clipboard).</summary>
    public void MarkDirty()
    {
        lock (_sync)
        {
            _savedSerial = UnreachableSerial;
        }

        RaiseStateChanged();
    }

    /// <summary>
    /// Discards the undo and redo history. A clean document stays clean; a dirty document stays dirty.
    /// </summary>
    /// <exception cref="InvalidOperationException">A transaction is open.</exception>
    public void Clear()
    {
        lock (_sync)
        {
            if (_openTransactions.Count > 0)
            {
                throw new InvalidOperationException("The history cannot be cleared while a transaction is open.");
            }

            ClearCore();
        }

        RaiseStateChanged();
    }

    /// <summary>
    /// Opens a transaction: commands executed until it completes are recorded as one undo step
    /// (<see cref="CommandTransaction.CommitAsync"/>) or reverted (<see cref="CommandTransaction.RollbackAsync"/>; also
    /// the effect of disposing an uncompleted transaction). Nested transactions flatten into the outermost one; rolling
    /// back a nested transaction reverts only the commands executed since it began.
    /// </summary>
    /// <param name="description">The description of the resulting undo step.</param>
    /// <param name="category">The category of the resulting undo step (inferred from the commands when omitted).</param>
    /// <returns>The transaction.</returns>
    public CommandTransaction BeginTransaction(string description, CommandCategory? category = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        CommandTransaction transaction;
        lock (_sync)
        {
            transaction = new CommandTransaction(this, description, category, _openTransactions.Count, _transactionBuffer.Count);
            _openTransactions.Add(transaction);
        }

        RaiseStateChanged();
        return transaction;
    }

    /// <summary>Discards all history and open transactions without undoing anything (document disposal).</summary>
    internal void ClearHistory()
    {
        lock (_sync)
        {
            foreach (var transaction in _openTransactions)
            {
                transaction.MarkCompleted(committed: false);
            }

            _openTransactions.Clear();
            _transactionBuffer.Clear();
            ClearCore();
        }
    }

    internal async Task CommitTransactionAsync(CommandTransaction transaction, CancellationToken ct)
    {
        await EnterAsync(ct);
        try
        {
            lock (_sync)
            {
                if (transaction.IsCompleted)
                {
                    throw new InvalidOperationException("The transaction has already completed.");
                }

                if (_openTransactions.Count == 0 || !ReferenceEquals(_openTransactions[^1], transaction))
                {
                    throw new InvalidOperationException("A nested transaction is still open; complete it before committing this one.");
                }

                _openTransactions.RemoveAt(_openTransactions.Count - 1);
                transaction.MarkCompleted(committed: true);
                if (transaction.IsOutermost && _transactionBuffer.Count > 0)
                {
                    var composite = new CompositeCommand(transaction.Description, _transactionBuffer, transaction.Category);
                    _transactionBuffer.Clear();
                    PushCore(composite, allowMerge: false);
                }
            }
        }
        finally
        {
            Exit();
        }
    }

    internal async Task RollbackTransactionAsync(CommandTransaction transaction, CancellationToken ct)
    {
        await EnterAsync(ct);
        try
        {
            IDocumentCommand[] toUndo;
            lock (_sync)
            {
                if (transaction.IsCompleted)
                {
                    return;
                }

                var index = _openTransactions.IndexOf(transaction);
                if (index < 0)
                {
                    throw new InvalidOperationException("The transaction does not belong to this stack.");
                }

                // Rolling back a transaction also closes every transaction nested inside it.
                for (var i = _openTransactions.Count - 1; i >= index; i--)
                {
                    _openTransactions[i].MarkCompleted(committed: false);
                    _openTransactions.RemoveAt(i);
                }

                var start = Math.Min(transaction.StartIndex, _transactionBuffer.Count);
                toUndo = _transactionBuffer.GetRange(start, _transactionBuffer.Count - start).ToArray();
                _transactionBuffer.RemoveRange(start, toUndo.Length);
            }

            var errors = new List<Exception>();
            for (var i = toUndo.Length - 1; i >= 0; i--)
            {
                try
                {
                    await toUndo[i].UndoAsync(CancellationToken.None);
                }
                catch (Exception ex)
                {
                    errors.Add(ex);
                }
            }

            if (errors.Count > 0)
            {
                throw new AggregateException(
                    string.Create(CultureInfo.InvariantCulture, $"Rolling back transaction '{transaction.Description}' failed for {errors.Count} command(s)."),
                    errors);
            }
        }
        finally
        {
            Exit();
        }
    }

    private void PushCore(IDocumentCommand command, bool allowMerge)
    {
        var justUndone = _redo.Count > 0;
        _redo.Clear();
        if (allowMerge && !justUndone && _undo.Count > 0 && _undo[^1].Serial != _savedSerial && _undo[^1].Command.TryMergeWith(command))
        {
            // The merged entry now represents a different document state: give it a fresh serial so that a save point
            // captured before the merge (GetCurrentSavePoint during an asynchronous save) no longer matches it.
            _undo[^1] = _undo[^1] with { Serial = NextSerial() };
            return;
        }

        _undo.Add(new Entry(command, NextSerial()));
        TrimUndoToCapacity();
    }

    private void TrimUndoToCapacity()
    {
        while (_undo.Count > _capacity)
        {
            // The state before the dropped entry becomes unreachable; if it was the save point the document stays dirty.
            _baseSerial = _undo[0].Serial;
            _undo.RemoveAt(0);
        }
    }

    private void ClearCore()
    {
        var wasDirty = _transactionBuffer.Count > 0 || CurrentSerial != _savedSerial;
        _undo.Clear();
        _redo.Clear();
        _baseSerial = NextSerial();
        _savedSerial = wasDirty ? UnreachableSerial : _baseSerial;
    }

    private long NextSerial() => ++_nextSerial;

    private async Task EnterAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        lock (_sync)
        {
            _isBusy = true;
        }

        RaiseStateChanged();
    }

    private void Exit()
    {
        lock (_sync)
        {
            _isBusy = false;
        }

        _gate.Release();
        RaiseStateChanged();
    }

    private void RaiseStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);

    private readonly record struct Entry(IDocumentCommand Command, long Serial);
}
