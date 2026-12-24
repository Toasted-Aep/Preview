using System.Collections.ObjectModel;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Overlay;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Overlay.Model;
using PreviewClone.Overlay.Serialization;

namespace PreviewClone.Overlay;

/// <summary>
/// The interactive vector markup layer of one document: an ordered list of immutable <see cref="OverlayItem"/>s
/// (back to front), a multi-selection and change notifications. Items live in document space (PDF: page points of
/// their own page, y-up; images: pixels, y-down).
/// </summary>
/// <remarks>
/// <para>Not thread-safe: use it from the thread that owns the document (the UI thread). Every mutation raises
/// <see cref="OverlayChanged"/> and <see cref="Changed"/> once, with the same <see cref="OverlayChangedEventArgs"/>.</para>
/// <para>Mutating methods are the primitives used by the undoable commands in <c>PreviewClone.Overlay.Commands</c>;
/// UI code should edit through those commands (via the document's <see cref="Core.Commands.UnifiedCommandStack"/>)
/// so that every markup edit is undoable.</para>
/// </remarks>
public sealed class OverlaySceneGraph : IOverlaySceneGraph
{
    private readonly List<OverlayItem> _items = [];
    private readonly Dictionary<Guid, OverlayItem> _byId = [];
    private readonly AnnotationRecordConverter _converter;

    /// <summary>Initializes an empty scene graph.</summary>
    /// <param name="documentKind">The kind of document the markup belongs to (<see cref="DocumentKind.Pdf"/> or <see cref="DocumentKind.Image"/>).</param>
    /// <param name="converter">The annotation converter (default: <see cref="AnnotationRecordConverter.Default"/>).</param>
    /// <exception cref="ArgumentException"><paramref name="documentKind"/> is <see cref="DocumentKind.Scene3D"/> or undefined.</exception>
    public OverlaySceneGraph(DocumentKind documentKind, AnnotationRecordConverter? converter = null)
    {
        Space = documentKind switch
        {
            DocumentKind.Pdf => CoordinateSpaceKind.PdfPagePoints,
            DocumentKind.Image => CoordinateSpaceKind.ImagePixels,
            _ => throw new ArgumentException("Vector markup exists only for PDF and image documents.", nameof(documentKind)),
        };

        DocumentKind = documentKind;
        _converter = converter ?? AnnotationRecordConverter.Default;
        Items = new ReadOnlyCollection<OverlayItem>(_items);
        Selection = new OverlaySelection(this);
    }

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <summary>Raised after every change, with the change kind and the affected items.</summary>
    public event EventHandler<OverlayChangedEventArgs>? OverlayChanged;

    /// <summary>Gets the document kind.</summary>
    public DocumentKind DocumentKind { get; }

    /// <summary>Gets the document coordinate space the items live in.</summary>
    public CoordinateSpaceKind Space { get; }

    /// <summary>Gets a value indicating whether document space is y-up (PDF user space).</summary>
    public bool IsYAxisUp => Space == CoordinateSpaceKind.PdfPagePoints;

    /// <summary>Gets the items in z-order (index 0 is drawn first, at the back).</summary>
    public IReadOnlyList<OverlayItem> Items { get; }

    /// <summary>Gets the selection.</summary>
    public OverlaySelection Selection { get; }

    /// <summary>Gets the revision, incremented on every change.</summary>
    public long Revision { get; private set; }

    /// <summary>
    /// Gets or sets the function resolving a page index to its <see cref="PdfPageRef.Id"/>, used by
    /// <see cref="LoadFrom"/> to stamp imported PDF items with their page identity.
    /// </summary>
    public Func<int, Guid?>? PageIdResolver { get; set; }

    /// <inheritdoc />
    public int Count => _items.Count;

    /// <inheritdoc />
    public bool IsEmpty => _items.Count == 0;

    /// <summary>Returns the item with <paramref name="id"/>, or <see langword="null"/>.</summary>
    /// <param name="id">The identifier.</param>
    /// <returns>The item.</returns>
    public OverlayItem? Find(Guid id) => _byId.GetValueOrDefault(id);

    /// <summary>Returns <see langword="true"/> when an item with <paramref name="id"/> exists.</summary>
    /// <param name="id">The identifier.</param>
    /// <returns>Whether it exists.</returns>
    public bool Contains(Guid id) => _byId.ContainsKey(id);

    /// <summary>Returns the z-index of the item, or -1.</summary>
    /// <param name="id">The identifier.</param>
    /// <returns>The index.</returns>
    public int IndexOf(Guid id)
    {
        if (!_byId.ContainsKey(id))
        {
            return -1;
        }

        for (var i = 0; i < _items.Count; i++)
        {
            if (_items[i].Id == id)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>Returns the items of one page (or image frame) in z-order.</summary>
    /// <param name="pageIndex">The page index.</param>
    /// <returns>The items.</returns>
    public IReadOnlyList<OverlayItem> GetItemsOnPage(int pageIndex) => _items.Where(i => i.PageIndex == pageIndex).ToArray();

    /// <summary>Returns the selected items in z-order.</summary>
    /// <returns>The selected items.</returns>
    public IReadOnlyList<OverlayItem> GetSelectedItems() => _items.Where(i => Selection.Contains(i.Id)).ToArray();

    /// <summary>Appends an item at the front of the z-order.</summary>
    /// <param name="item">The item.</param>
    /// <exception cref="InvalidOperationException">An item with the same identifier exists.</exception>
    public void Add(OverlayItem item) => Insert(_items.Count, item);

    /// <summary>Inserts an item at a z-index.</summary>
    /// <param name="index">The z-index in [0, <see cref="Count"/>].</param>
    /// <param name="item">The item.</param>
    /// <exception cref="InvalidOperationException">An item with the same identifier exists.</exception>
    public void Insert(int index, OverlayItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(index, _items.Count);
        EnsureNew(item);
        _items.Insert(index, item);
        _byId.Add(item.Id, item);
        Raise(OverlayChangeKind.Added, [item.Id]);
    }

    /// <summary>
    /// Inserts several items at the given z-indices (applied in ascending index order, each index referring to the final
    /// position), raising one <see cref="OverlayChangeKind.Added"/> notification.
    /// </summary>
    /// <param name="entries">The items and their target z-indices; a <see langword="null"/> index appends.</param>
    /// <exception cref="InvalidOperationException">An identifier already exists or is repeated.</exception>
    public void InsertRange(IEnumerable<(OverlayItem Item, int? Index)> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var list = entries.ToList();
        if (list.Count == 0)
        {
            return;
        }

        var seen = new HashSet<Guid>();
        foreach (var (item, _) in list)
        {
            ArgumentNullException.ThrowIfNull(item, nameof(entries));
            EnsureNew(item);
            if (!seen.Add(item.Id))
            {
                throw new InvalidOperationException($"Item {item.Id} appears twice.");
            }
        }

        foreach (var (item, index) in list.Where(e => e.Index is not null).OrderBy(e => e.Index!.Value))
        {
            _items.Insert(Math.Clamp(index!.Value, 0, _items.Count), item);
            _byId.Add(item.Id, item);
        }

        foreach (var (item, _) in list.Where(e => e.Index is null))
        {
            _items.Add(item);
            _byId.Add(item.Id, item);
        }

        Raise(OverlayChangeKind.Added, list.Select(e => e.Item.Id).ToArray());
    }

    /// <summary>Removes an item (and deselects it).</summary>
    /// <param name="id">The identifier.</param>
    /// <returns><see langword="true"/> when the item existed.</returns>
    public bool Remove(Guid id) => RemoveRange([id]).Count > 0;

    /// <summary>Removes several items, raising one <see cref="OverlayChangeKind.Removed"/> notification.</summary>
    /// <param name="ids">The identifiers (unknown ones are ignored).</param>
    /// <returns>The removed items with the z-index each had before the removal, in ascending index order.</returns>
    public IReadOnlyList<(OverlayItem Item, int Index)> RemoveRange(IEnumerable<Guid> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var targets = ids.Where(_byId.ContainsKey).ToHashSet();
        if (targets.Count == 0)
        {
            return [];
        }

        var removed = new List<(OverlayItem Item, int Index)>();
        for (var i = 0; i < _items.Count; i++)
        {
            if (targets.Contains(_items[i].Id))
            {
                removed.Add((_items[i], i));
            }
        }

        _items.RemoveAll(item => targets.Contains(item.Id));
        foreach (var id in targets)
        {
            _byId.Remove(id);
        }

        Selection.Prune();
        Raise(OverlayChangeKind.Removed, removed.Select(r => r.Item.Id).ToArray());
        return removed;
    }

    /// <summary>Replaces an item with an edited version that has the same identifier.</summary>
    /// <param name="item">The edited item.</param>
    /// <exception cref="KeyNotFoundException">No item has that identifier.</exception>
    public void Replace(OverlayItem item) => ReplaceRange([item]);

    /// <summary>Replaces several items (matched by identifier), raising one <see cref="OverlayChangeKind.Modified"/> notification.</summary>
    /// <param name="items">The edited items.</param>
    /// <exception cref="KeyNotFoundException">An identifier is unknown.</exception>
    public void ReplaceRange(IEnumerable<OverlayItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var list = items.ToList();
        foreach (var item in list)
        {
            ArgumentNullException.ThrowIfNull(item, nameof(items));
            if (!_byId.ContainsKey(item.Id))
            {
                throw new KeyNotFoundException($"No markup item has the identifier {item.Id}.");
            }
        }

        if (list.Count == 0)
        {
            return;
        }

        var replacements = list.GroupBy(i => i.Id).ToDictionary(g => g.Key, g => g.Last());
        for (var i = 0; i < _items.Count; i++)
        {
            if (replacements.TryGetValue(_items[i].Id, out var replacement))
            {
                _items[i] = replacement;
                _byId[replacement.Id] = replacement;
            }
        }

        Raise(OverlayChangeKind.Modified, replacements.Keys.ToArray());
    }

    /// <summary>
    /// Sets the z-order. <paramref name="order"/> must be a permutation of the current identifiers.
    /// </summary>
    /// <param name="order">The identifiers back to front.</param>
    /// <exception cref="ArgumentException"><paramref name="order"/> is not a permutation of the items.</exception>
    public void SetOrder(IReadOnlyList<Guid> order)
    {
        ArgumentNullException.ThrowIfNull(order);
        if (order.Count != _items.Count || order.Distinct().Count() != order.Count || order.Any(id => !_byId.ContainsKey(id)))
        {
            throw new ArgumentException("The order must list every item exactly once.", nameof(order));
        }

        if (order.SequenceEqual(_items.Select(i => i.Id)))
        {
            return;
        }

        var reordered = order.Select(id => _byId[id]).ToList();
        _items.Clear();
        _items.AddRange(reordered);
        Raise(OverlayChangeKind.Reordered, order.ToArray());
    }

    /// <summary>Replaces the whole content with <paramref name="items"/> (one <see cref="OverlayChangeKind.Reset"/> notification).</summary>
    /// <param name="items">The items back to front.</param>
    /// <exception cref="InvalidOperationException">An identifier is repeated.</exception>
    public void Load(IEnumerable<OverlayItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var list = items.ToList();
        var ids = new HashSet<Guid>();
        foreach (var item in list)
        {
            ArgumentNullException.ThrowIfNull(item, nameof(items));
            if (!ids.Add(item.Id))
            {
                throw new InvalidOperationException($"Item {item.Id} appears twice.");
            }
        }

        _items.Clear();
        _byId.Clear();
        _items.AddRange(list);
        foreach (var item in list)
        {
            _byId.Add(item.Id, item);
        }

        Selection.Prune();
        Raise(OverlayChangeKind.Reset, []);
    }

    /// <inheritdoc />
    /// <remarks>Items whose kind PDF lacks are mapped to the closest PDF kind; see <see cref="AnnotationRecordConverter"/>.</remarks>
    public IReadOnlyList<AnnotationRecord> ToAnnotationRecords() => _items.Select(_converter.ToRecord).ToArray();

    /// <inheritdoc />
    public void LoadFrom(IEnumerable<AnnotationRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        var items = new List<OverlayItem>();
        foreach (var record in records)
        {
            ArgumentNullException.ThrowIfNull(record, nameof(records));
            var item = _converter.FromRecord(record);
            if (PageIdResolver?.Invoke(record.PageIndex) is { } pageId)
            {
                item = item with { PageId = pageId };
            }

            items.Add(item);
        }

        // Duplicate identifiers in a file (copy-pasted annotations) get fresh ones instead of failing the load.
        var seen = new HashSet<Guid>();
        for (var i = 0; i < items.Count; i++)
        {
            if (!seen.Add(items[i].Id))
            {
                items[i] = items[i].WithNewIdentity();
                seen.Add(items[i].Id);
            }
        }

        Load(items);
    }

    /// <inheritdoc />
    public void Clear()
    {
        if (_items.Count == 0)
        {
            return;
        }

        Load([]);
    }

    /// <summary>
    /// Re-resolves <see cref="OverlayItem.PageIndex"/> from <see cref="OverlayItem.PageId"/> after the PDF page order
    /// changed. Items whose page no longer exists are left untouched and returned, so the structural command can delete
    /// them in the same transaction (and restore them on undo).
    /// </summary>
    /// <param name="pageIndexOf">Returns the current index of a page, or <see langword="null"/> when it was removed.</param>
    /// <returns>The identifiers of items whose page no longer exists.</returns>
    public IReadOnlyList<Guid> SyncPageIndices(Func<Guid, int?> pageIndexOf)
    {
        ArgumentNullException.ThrowIfNull(pageIndexOf);
        var orphans = new List<Guid>();
        var updates = new List<OverlayItem>();
        foreach (var item in _items)
        {
            if (item.PageId is not { } pageId)
            {
                continue;
            }

            if (pageIndexOf(pageId) is { } index)
            {
                if (index != item.PageIndex)
                {
                    updates.Add(item with { PageIndex = index });
                }
            }
            else
            {
                orphans.Add(item.Id);
            }
        }

        if (updates.Count > 0)
        {
            ReplaceRange(updates);
        }

        return orphans;
    }

    /// <summary>
    /// Returns the staged redactions of PDF pages as <see cref="RedactionRect"/>s. An item without a page identifier is
    /// resolved through <see cref="PageIdResolver"/>; items whose page stays unknown, and empty boxes, are skipped.
    /// </summary>
    /// <returns>The redaction rectangles, in z-order.</returns>
    public IReadOnlyList<RedactionRect> GetStagedRedactions()
        => _items.OfType<StagedRedactionItem>()
            .Select(ToRedactionRect)
            .OfType<RedactionRect>()
            .ToArray();

    /// <summary>Returns the staged redactions of one page as <see cref="RedactionRect"/>s (see <see cref="GetStagedRedactions()"/>).</summary>
    /// <param name="pageIndex">The zero-based page index.</param>
    /// <returns>The page's redaction rectangles, in z-order.</returns>
    public IReadOnlyList<RedactionRect> GetStagedRedactions(int pageIndex)
        => _items.OfType<StagedRedactionItem>()
            .Where(r => r.PageIndex == pageIndex)
            .Select(ToRedactionRect)
            .OfType<RedactionRect>()
            .ToArray();

    /// <summary>Returns the staged redactions grouped by page index (pages without redactions are absent).</summary>
    /// <returns>The redaction rectangles per page index, ordered by page.</returns>
    public IReadOnlyDictionary<int, IReadOnlyList<RedactionRect>> GetStagedRedactionsByPage()
    {
        var result = new SortedDictionary<int, IReadOnlyList<RedactionRect>>();
        foreach (var group in _items.OfType<StagedRedactionItem>().GroupBy(r => r.PageIndex))
        {
            var rects = group.Select(ToRedactionRect).OfType<RedactionRect>().ToArray();
            if (rects.Length > 0)
            {
                result[group.Key] = rects;
            }
        }

        return result;
    }

    private RedactionRect? ToRedactionRect(StagedRedactionItem item)
        => !item.Rect.IsEmpty && (item.PageId ?? PageIdResolver?.Invoke(item.PageIndex)) is { } pageId
            ? new RedactionRect(item.Id, pageId, item.Rect)
            : null;

    private void EnsureNew(OverlayItem item)
    {
        if (_byId.ContainsKey(item.Id))
        {
            throw new InvalidOperationException($"A markup item with the identifier {item.Id} already exists.");
        }
    }

    private void Raise(OverlayChangeKind kind, IReadOnlyList<Guid> ids)
    {
        Revision++;
        var args = new OverlayChangedEventArgs(kind, ids, Revision);
        OverlayChanged?.Invoke(this, args);
        Changed?.Invoke(this, args);
    }
}
