using PreviewClone.Overlay.Model;

namespace PreviewClone.Overlay;

/// <summary>
/// The markup of one page at one moment, compared by content: a cached page rendition that includes the markup (a sidebar
/// thumbnail) is current as long as the page's snapshot still matches. Items are immutable, so capturing copies references
/// only. The page index and identity of the items are ignored, so reordering pages keeps their renditions.
/// </summary>
public sealed class PageMarkupSnapshot
{
    private readonly IReadOnlyList<OverlayItem> _items;

    private PageMarkupSnapshot(IReadOnlyList<OverlayItem> items) => _items = items;

    /// <summary>Gets the snapshot of a page without markup.</summary>
    public static PageMarkupSnapshot Empty { get; } = new([]);

    /// <summary>Gets a value indicating whether the page has no markup.</summary>
    public bool IsEmpty => _items.Count == 0;

    /// <summary>Captures the markup of a page.</summary>
    /// <param name="graph">The scene graph, or <see langword="null"/> when the document has none.</param>
    /// <param name="pageIndex">The page index.</param>
    /// <returns>The snapshot.</returns>
    public static PageMarkupSnapshot Capture(OverlaySceneGraph? graph, int pageIndex)
    {
        if (graph is null || graph.IsEmpty)
        {
            return Empty;
        }

        var items = graph.GetItemsOnPage(pageIndex);
        return items.Count == 0 ? Empty : new PageMarkupSnapshot(items);
    }

    /// <summary>Returns whether <paramref name="other"/> holds the same items in the same order.</summary>
    /// <param name="other">The other snapshot.</param>
    /// <returns><see langword="true"/> when both would look the same.</returns>
    public bool Matches(PageMarkupSnapshot? other)
    {
        if (other is null || other._items.Count != _items.Count)
        {
            return false;
        }

        for (var i = 0; i < _items.Count; i++)
        {
            if (!ReferenceEquals(_items[i], other._items[i]) && Normalize(_items[i]) != Normalize(other._items[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static OverlayItem Normalize(OverlayItem item) => item with { PageIndex = 0, PageId = null, Modified = null };
}
