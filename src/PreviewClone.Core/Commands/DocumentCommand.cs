namespace PreviewClone.Core.Commands;

/// <summary>Convenience base class for <see cref="IDocumentCommand"/> implementations.</summary>
public abstract class DocumentCommand : IDocumentCommand
{
    /// <summary>Initializes the command.</summary>
    /// <param name="description">The user-facing description.</param>
    /// <param name="category">The edit category.</param>
    /// <exception cref="ArgumentException"><paramref name="description"/> is empty.</exception>
    protected DocumentCommand(string description, CommandCategory category)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        Description = description;
        Category = category;
    }

    /// <inheritdoc />
    public string Description { get; }

    /// <inheritdoc />
    public CommandCategory Category { get; }

    /// <inheritdoc />
    public abstract ValueTask ExecuteAsync(CancellationToken ct);

    /// <inheritdoc />
    public abstract ValueTask UndoAsync(CancellationToken ct);

    /// <inheritdoc />
    public virtual bool TryMergeWith(IDocumentCommand next) => false;

    /// <inheritdoc />
    public override string ToString() => $"{Description} ({Category})";
}
