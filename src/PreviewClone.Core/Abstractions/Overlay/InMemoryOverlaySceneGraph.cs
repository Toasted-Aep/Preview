using PreviewClone.Core.Abstractions.Annotations;

namespace PreviewClone.Core.Abstractions.Overlay;

/// <summary>
/// A minimal <see cref="IOverlaySceneGraph"/> that stores annotation records as-is. Used as the default overlay of a
/// <see cref="Documents.PreviewDocument"/> created without one (tests, documents opened before the Overlay library's
/// factory is available); the Overlay library provides the full interactive model.
/// </summary>
public sealed class InMemoryOverlaySceneGraph : IOverlaySceneGraph
{
    private readonly List<AnnotationRecord> _records = [];

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <inheritdoc />
    public int Count => _records.Count;

    /// <inheritdoc />
    public bool IsEmpty => _records.Count == 0;

    /// <summary>Adds one record.</summary>
    /// <param name="record">The record.</param>
    public void Add(AnnotationRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        _records.Add(record);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Removes the record with <paramref name="id"/>.</summary>
    /// <param name="id">The annotation identifier.</param>
    /// <returns><see langword="true"/> when a record was removed.</returns>
    public bool Remove(Guid id)
    {
        var removed = _records.RemoveAll(r => r.Id == id) > 0;
        if (removed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return removed;
    }

    /// <inheritdoc />
    public IReadOnlyList<AnnotationRecord> ToAnnotationRecords() => _records.ToArray();

    /// <inheritdoc />
    public void LoadFrom(IEnumerable<AnnotationRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        var incoming = records.ToArray();
        if (Array.IndexOf(incoming, null) >= 0)
        {
            throw new ArgumentException("Records must not contain null.", nameof(records));
        }

        _records.Clear();
        _records.AddRange(incoming);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <inheritdoc />
    public void Clear()
    {
        if (_records.Count == 0)
        {
            return;
        }

        _records.Clear();
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
