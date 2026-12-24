namespace PreviewClone.Core.Commands;

/// <summary>
/// Sets a value through a setter and restores the previous value on undo. Consecutive commands with an equal, non-null
/// merge key executed within the merge window of each other collapse into one undo step (slider and handle drags).
/// </summary>
/// <typeparam name="T">The value type.</typeparam>
public sealed class PropertyChangeCommand<T> : DocumentCommand
{
    /// <summary>The default merge window.</summary>
    public static readonly TimeSpan DefaultMergeWindow = TimeSpan.FromMilliseconds(750);

    private readonly Action<T> _setter;
    private readonly TimeProvider _timeProvider;

    /// <summary>Initializes a command with explicit old and new values.</summary>
    /// <param name="description">The user-facing description.</param>
    /// <param name="category">The edit category.</param>
    /// <param name="setter">Assigns the value.</param>
    /// <param name="oldValue">The value restored on undo.</param>
    /// <param name="newValue">The value applied on execute.</param>
    /// <param name="mergeKey">The merge key; <see langword="null"/> disables merging.</param>
    /// <param name="mergeWindow">The maximum gap between merged edits (<see cref="DefaultMergeWindow"/> when omitted).</param>
    /// <param name="timeProvider">The clock (<see cref="TimeProvider.System"/> when omitted).</param>
    public PropertyChangeCommand(
        string description,
        CommandCategory category,
        Action<T> setter,
        T oldValue,
        T newValue,
        object? mergeKey = null,
        TimeSpan? mergeWindow = null,
        TimeProvider? timeProvider = null)
        : base(description, category)
    {
        _setter = setter ?? throw new ArgumentNullException(nameof(setter));
        if (mergeWindow is { } window && window < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(mergeWindow), window, "The merge window must not be negative.");
        }

        _timeProvider = timeProvider ?? TimeProvider.System;
        OldValue = oldValue;
        NewValue = newValue;
        MergeKey = mergeKey;
        MergeWindow = mergeWindow ?? DefaultMergeWindow;
        CreatedAt = _timeProvider.GetUtcNow();
        LastMergedAt = CreatedAt;
    }

    /// <summary>Initializes a command that captures the old value from <paramref name="getter"/> now.</summary>
    /// <param name="description">The user-facing description.</param>
    /// <param name="category">The edit category.</param>
    /// <param name="getter">Reads the current value (called once, by this constructor).</param>
    /// <param name="setter">Assigns the value.</param>
    /// <param name="newValue">The value applied on execute.</param>
    /// <param name="mergeKey">The merge key; <see langword="null"/> disables merging.</param>
    /// <param name="mergeWindow">The maximum gap between merged edits.</param>
    /// <param name="timeProvider">The clock.</param>
    public PropertyChangeCommand(
        string description,
        CommandCategory category,
        Func<T> getter,
        Action<T> setter,
        T newValue,
        object? mergeKey = null,
        TimeSpan? mergeWindow = null,
        TimeProvider? timeProvider = null)
        : this(description, category, setter, (getter ?? throw new ArgumentNullException(nameof(getter)))(), newValue, mergeKey, mergeWindow, timeProvider)
    {
    }

    /// <summary>Gets the value restored on undo.</summary>
    public T OldValue { get; }

    /// <summary>Gets the value applied on execute (updated when later edits are merged in).</summary>
    public T NewValue { get; private set; }

    /// <summary>Gets the merge key, or <see langword="null"/> when merging is disabled.</summary>
    public object? MergeKey { get; }

    /// <summary>Gets the merge window.</summary>
    public TimeSpan MergeWindow { get; }

    /// <summary>Gets the creation time of this command.</summary>
    public DateTimeOffset CreatedAt { get; }

    /// <summary>Gets the creation time of the most recent command merged into this one (or <see cref="CreatedAt"/>).</summary>
    public DateTimeOffset LastMergedAt { get; private set; }

    /// <inheritdoc />
    public override ValueTask ExecuteAsync(CancellationToken ct)
    {
        _setter(NewValue);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public override ValueTask UndoAsync(CancellationToken ct)
    {
        _setter(OldValue);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public override bool TryMergeWith(IDocumentCommand next)
    {
        if (next is not PropertyChangeCommand<T> other
            || ReferenceEquals(other, this)
            || MergeKey is null
            || !Equals(MergeKey, other.MergeKey)
            || other.Category != Category)
        {
            return false;
        }

        var gap = other.CreatedAt - LastMergedAt;
        if (gap < TimeSpan.Zero || gap > MergeWindow)
        {
            return false;
        }

        NewValue = other.NewValue;
        LastMergedAt = other.CreatedAt;
        return true;
    }
}
