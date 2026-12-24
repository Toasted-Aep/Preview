using PreviewClone.Core.Abstractions.Rendering;

namespace PreviewClone.Rendering.Internal;

/// <summary>
/// A least-recently-used cache keyed by <see cref="TileKey"/> with a byte budget. Every access carries a "use stamp"
/// (the renderer's frame serial); eviction never removes entries used at or after a protected stamp, so tiles drawn in the
/// frame being recorded survive even when the frame alone exceeds the budget. Pure data structure: the caller releases
/// evicted values (deferred until the GPU is done with them). Not thread-safe.
/// </summary>
/// <typeparam name="TValue">The cached value (a GPU texture handle in the renderer).</typeparam>
internal sealed class TileLruCache<TValue>
{
    private readonly Dictionary<TileKey, LinkedListNode<Entry>> _map = [];
    private readonly LinkedList<Entry> _order = new(); // First = most recently used.

    /// <summary>Initializes the cache.</summary>
    /// <param name="budgetBytes">The byte budget (non-negative).</param>
    public TileLruCache(long budgetBytes)
    {
        BudgetBytes = budgetBytes;
    }

    /// <summary>Gets or sets the byte budget.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public long BudgetBytes
    {
        get;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            field = value;
        }
    }

    /// <summary>Gets the total size of the cached entries in bytes.</summary>
    public long TotalBytes { get; private set; }

    /// <summary>Gets the number of cached entries.</summary>
    public int Count => _map.Count;

    /// <summary>Gets the cached values, most recently used first.</summary>
    public IEnumerable<TValue> Values => _order.Select(static e => e.Value);

    /// <summary>Returns <see langword="true"/> when <paramref name="key"/> is cached (does not touch the LRU order).</summary>
    /// <param name="key">The key.</param>
    /// <returns>Whether the key is cached.</returns>
    public bool ContainsKey(TileKey key) => _map.ContainsKey(key);

    /// <summary>Looks up <paramref name="key"/> and marks it most recently used with <paramref name="useStamp"/>.</summary>
    /// <param name="key">The key.</param>
    /// <param name="useStamp">The current use stamp.</param>
    /// <param name="value">The cached value.</param>
    /// <returns>Whether the key was cached.</returns>
    public bool TryGet(TileKey key, long useStamp, out TValue value)
    {
        if (_map.TryGetValue(key, out var node))
        {
            node.Value.LastUse = Math.Max(node.Value.LastUse, useStamp);
            _order.Remove(node);
            _order.AddFirst(node);
            value = node.Value.Value;
            return true;
        }

        value = default!;
        return false;
    }

    /// <summary>Adds a new entry as most recently used.</summary>
    /// <param name="key">The key (must not be cached).</param>
    /// <param name="value">The value.</param>
    /// <param name="bytes">The entry size in bytes.</param>
    /// <param name="useStamp">The current use stamp.</param>
    /// <exception cref="ArgumentException">The key is already cached.</exception>
    public void Add(TileKey key, TValue value, long bytes, long useStamp)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        if (_map.ContainsKey(key))
        {
            throw new ArgumentException($"Tile {key} is already cached.", nameof(key));
        }

        var node = _order.AddFirst(new Entry(key, value, bytes) { LastUse = useStamp });
        _map.Add(key, node);
        TotalBytes += bytes;
    }

    /// <summary>Removes <paramref name="key"/>.</summary>
    /// <param name="key">The key.</param>
    /// <param name="value">The removed value.</param>
    /// <returns>Whether the key was cached.</returns>
    public bool Remove(TileKey key, out TValue value)
    {
        if (_map.Remove(key, out var node))
        {
            _order.Remove(node);
            TotalBytes -= node.Value.Bytes;
            value = node.Value.Value;
            return true;
        }

        value = default!;
        return false;
    }

    /// <summary>
    /// Evicts least-recently-used entries last used before <paramref name="protectedStamp"/> until the cache fits its budget.
    /// </summary>
    /// <param name="protectedStamp">Entries used at or after this stamp are kept.</param>
    /// <param name="evicted">Receives the evicted values (oldest first).</param>
    /// <returns>The number of evicted entries.</returns>
    public int EvictToBudget(long protectedStamp, ICollection<TValue> evicted)
    {
        ArgumentNullException.ThrowIfNull(evicted);
        var count = 0;
        while (TotalBytes > BudgetBytes && TryEvictOldest(protectedStamp, out _, out var value))
        {
            evicted.Add(value);
            count++;
        }

        return count;
    }

    /// <summary>Evicts the least-recently-used entry if it was last used before <paramref name="protectedStamp"/>.</summary>
    /// <param name="protectedStamp">Entries used at or after this stamp are kept.</param>
    /// <param name="key">The evicted key.</param>
    /// <param name="value">The evicted value.</param>
    /// <returns>Whether an entry was evicted.</returns>
    public bool TryEvictOldest(long protectedStamp, out TileKey key, out TValue value)
    {
        var last = _order.Last;
        if (last is null || last.Value.LastUse >= protectedStamp)
        {
            key = default;
            value = default!;
            return false;
        }

        key = last.Value.Key;
        return Remove(key, out value);
    }

    /// <summary>Removes every entry of some sources.</summary>
    /// <param name="sourceIds">The sources.</param>
    /// <param name="removed">Receives the removed values.</param>
    public void RemoveSources(IReadOnlySet<Guid> sourceIds, ICollection<TValue> removed)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        ArgumentNullException.ThrowIfNull(removed);
        for (var node = _order.First; node is not null;)
        {
            var next = node.Next;
            if (sourceIds.Contains(node.Value.Key.SourceId) && Remove(node.Value.Key, out var value))
            {
                removed.Add(value);
            }

            node = next;
        }
    }

    /// <summary>Removes every entry.</summary>
    /// <param name="removed">Receives the removed values.</param>
    public void Clear(ICollection<TValue> removed)
    {
        ArgumentNullException.ThrowIfNull(removed);
        foreach (var entry in _order)
        {
            removed.Add(entry.Value);
        }

        _order.Clear();
        _map.Clear();
        TotalBytes = 0;
    }

    private sealed class Entry(TileKey key, TValue value, long bytes)
    {
        public TileKey Key { get; } = key;

        public TValue Value { get; } = value;

        public long Bytes { get; } = bytes;

        public long LastUse { get; set; }
    }
}
