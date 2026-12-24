using PreviewClone.Core.Documents;

namespace PreviewClone.App.Canvas;

/// <summary>Identifies a rendered PDF tile independently of the page's current index.</summary>
/// <param name="DocumentId">The document.</param>
/// <param name="PageId">The <see cref="PdfPageRef.Id"/>.</param>
/// <param name="ContentHash">A hash of the page geometry, crop box and content epoch.</param>
/// <param name="Level">The quantized scale level (<see cref="TileMath.PreviewLevel"/> for the whole-page preview).</param>
/// <param name="Column">The tile column.</param>
/// <param name="Row">The tile row.</param>
public readonly record struct PdfTileId(Guid DocumentId, Guid PageId, long ContentHash, int Level, int Column, int Row);

/// <summary>A byte-bounded LRU cache of rendered tiles (UI thread only).</summary>
public sealed class TileCache
{
    private readonly long _capacityBytes;
    private readonly Dictionary<PdfTileId, LinkedListNode<(PdfTileId Key, ImageFrameBuffer Buffer)>> _map = [];
    private readonly LinkedList<(PdfTileId Key, ImageFrameBuffer Buffer)> _lru = new();

    /// <summary>Initializes the cache.</summary>
    /// <param name="capacityBytes">The maximum total pixel bytes kept.</param>
    public TileCache(long capacityBytes = 384L * 1024 * 1024)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacityBytes, 1);
        _capacityBytes = capacityBytes;
    }

    /// <summary>Gets the total bytes held.</summary>
    public long SizeBytes { get; private set; }

    /// <summary>Gets the number of tiles held.</summary>
    public int Count => _map.Count;

    /// <summary>Returns a cached tile and marks it most recently used.</summary>
    /// <param name="key">The tile identity.</param>
    /// <param name="buffer">The pixels.</param>
    /// <returns>Whether the tile is cached.</returns>
    public bool TryGet(PdfTileId key, out ImageFrameBuffer buffer)
    {
        if (_map.TryGetValue(key, out var node))
        {
            _lru.Remove(node);
            _lru.AddFirst(node);
            buffer = node.Value.Buffer;
            return true;
        }

        buffer = null!;
        return false;
    }

    /// <summary>Returns whether a tile is cached without touching its recency.</summary>
    /// <param name="key">The tile identity.</param>
    /// <returns>Whether the tile is cached.</returns>
    public bool Contains(PdfTileId key) => _map.ContainsKey(key);

    /// <summary>Adds or replaces a tile, evicting the least recently used tiles over capacity.</summary>
    /// <param name="key">The tile identity.</param>
    /// <param name="buffer">The pixels.</param>
    public void Add(PdfTileId key, ImageFrameBuffer buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        Remove(key);
        var node = _lru.AddFirst((key, buffer));
        _map[key] = node;
        SizeBytes += buffer.ByteCount;
        while (SizeBytes > _capacityBytes && _lru.Last is { } last && !ReferenceEquals(last, node))
        {
            Remove(last.Value.Key);
        }
    }

    /// <summary>Removes every tile of a document.</summary>
    /// <param name="documentId">The document.</param>
    public void RemoveDocument(Guid documentId)
    {
        foreach (var key in _map.Keys.Where(k => k.DocumentId == documentId).ToArray())
        {
            Remove(key);
        }
    }

    /// <summary>Removes every tile.</summary>
    public void Clear()
    {
        _map.Clear();
        _lru.Clear();
        SizeBytes = 0;
    }

    private void Remove(PdfTileId key)
    {
        if (_map.Remove(key, out var node))
        {
            _lru.Remove(node);
            SizeBytes -= node.Value.Buffer.ByteCount;
        }
    }
}
