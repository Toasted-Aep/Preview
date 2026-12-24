namespace PreviewClone.Core.Abstractions.Pdf;

/// <summary>One row inserted into the Search Results list.</summary>
/// <param name="DisplayIndex">The row position in the list after this and all earlier insertions of the same change.</param>
/// <param name="HitIndex">The index of the hit in <see cref="PdfSearchResultSet.Hits"/>.</param>
public readonly record struct PdfSearchInsertion(int DisplayIndex, int HitIndex);

/// <summary>How the Search Results list changed after <see cref="PdfSearchResultSet.Add"/>.</summary>
/// <param name="IsReset">Whether existing rows moved, so the list must be rebuilt from <see cref="PdfSearchResultSet.DisplayOrder"/>.</param>
/// <param name="Insertions">When not a reset: the rows to insert, in ascending display order.</param>
public sealed record PdfSearchResultChange(bool IsReset, IReadOnlyList<PdfSearchInsertion> Insertions)
{
    /// <summary>Gets the change that requires no update.</summary>
    public static PdfSearchResultChange None { get; } = new(false, []);
}

/// <summary>
/// The results of one search, as the sidebar's Search Results list shows them (MILESTONES "PDF viewing": live search
/// ranking/filtering the sidebar). Hits arrive incrementally (streamed page by page); the set keeps them in arrival order in
/// <see cref="Hits"/> and maintains the display order for the chosen <see cref="SortOrder"/>:
/// <list type="bullet">
/// <item><see cref="PdfSearchSortOrder.SearchRank"/>: pages with more hits first, ties in document order, and each page's
/// hits in the order they were found;</item>
/// <item><see cref="PdfSearchSortOrder.PageOrder"/>: document order.</item>
/// </list>
/// It also owns the current hit, so the list selection, next/previous stepping (which follows the list order) and the
/// canvas emphasis always agree. Not thread-safe: use it from one thread (the UI thread).
/// </summary>
public sealed class PdfSearchResultSet
{
    private readonly List<PdfSearchHit> _hits = [];
    private readonly Dictionary<int, int> _hitsPerPage = [];
    private List<int> _order = [];
    private int[] _displayIndexOfHit = [];

    /// <summary>Initializes an empty result set.</summary>
    /// <param name="query">The query the hits answer.</param>
    /// <param name="sortOrder">The initial display order.</param>
    public PdfSearchResultSet(string query, PdfSearchSortOrder sortOrder = PdfSearchSortOrder.SearchRank)
    {
        Query = query ?? string.Empty;
        SortOrder = sortOrder;
    }

    /// <summary>Gets the query.</summary>
    public string Query { get; }

    /// <summary>Gets the display order.</summary>
    public PdfSearchSortOrder SortOrder { get; private set; }

    /// <summary>Gets the hits in arrival order (indices into this list are stable "hit indices").</summary>
    public IReadOnlyList<PdfSearchHit> Hits => _hits;

    /// <summary>Gets the hit indices in display (list) order.</summary>
    public IReadOnlyList<int> DisplayOrder => _order;

    /// <summary>Gets the number of distinct pages with hits.</summary>
    public int PageCount => _hitsPerPage.Count;

    /// <summary>Gets the current hit index, or -1.</summary>
    public int CurrentHitIndex { get; private set; } = -1;

    /// <summary>Gets the current hit, or <see langword="null"/>.</summary>
    public PdfSearchHit? CurrentHit => CurrentHitIndex >= 0 ? _hits[CurrentHitIndex] : null;

    /// <summary>Gets the list row of the current hit, or -1.</summary>
    public int CurrentDisplayIndex => CurrentHitIndex >= 0 ? _displayIndexOfHit[CurrentHitIndex] : -1;

    /// <summary>Returns the list row of a hit.</summary>
    /// <param name="hitIndex">The hit index.</param>
    /// <returns>The row, or -1 for an unknown index.</returns>
    public int DisplayIndexOf(int hitIndex) => (uint)hitIndex < (uint)_hits.Count ? _displayIndexOfHit[hitIndex] : -1;

    /// <summary>Returns how many hits a page has.</summary>
    /// <param name="pageIndex">The page index.</param>
    /// <returns>The count.</returns>
    public int HitCountOnPage(int pageIndex) => _hitsPerPage.TryGetValue(pageIndex, out var count) ? count : 0;

    /// <summary>Adds streamed hits and reports how the list changes.</summary>
    /// <param name="hits">The new hits (any pages; typically the hits of the next pages searched).</param>
    /// <returns>Insertions when every existing row keeps its relative order, otherwise a reset.</returns>
    public PdfSearchResultChange Add(IReadOnlyList<PdfSearchHit> hits)
    {
        ArgumentNullException.ThrowIfNull(hits);
        if (hits.Count == 0)
        {
            return PdfSearchResultChange.None;
        }

        var oldCount = _hits.Count;
        foreach (var hit in hits)
        {
            ArgumentNullException.ThrowIfNull(hit, nameof(hits));
            _hits.Add(hit);
            _hitsPerPage[hit.PageIndex] = HitCountOnPage(hit.PageIndex) + 1;
        }

        var previous = _order;
        Reorder();

        // The old rows must appear in the new order as a subsequence (only new hits interleaved) to be patched in place.
        var insertions = new List<PdfSearchInsertion>(_hits.Count - oldCount);
        var p = 0;
        for (var i = 0; i < _order.Count; i++)
        {
            var hitIndex = _order[i];
            if (hitIndex >= oldCount)
            {
                insertions.Add(new PdfSearchInsertion(i, hitIndex));
            }
            else if (p < previous.Count && previous[p] == hitIndex)
            {
                p++;
            }
            else
            {
                return new PdfSearchResultChange(true, []);
            }
        }

        return new PdfSearchResultChange(false, insertions);
    }

    /// <summary>Changes the display order (the list must be rebuilt from <see cref="DisplayOrder"/>; the current hit is kept).</summary>
    /// <param name="sortOrder">The new order.</param>
    /// <returns>Whether the order changed.</returns>
    public bool SetSortOrder(PdfSearchSortOrder sortOrder)
    {
        if (sortOrder == SortOrder)
        {
            return false;
        }

        SortOrder = sortOrder;
        Reorder();
        return true;
    }

    /// <summary>Makes a hit the current one.</summary>
    /// <param name="hitIndex">The hit index, or -1 to clear.</param>
    /// <returns>Whether the index was valid (or -1).</returns>
    public bool Select(int hitIndex)
    {
        if (hitIndex < -1 || hitIndex >= _hits.Count)
        {
            return false;
        }

        CurrentHitIndex = hitIndex;
        return true;
    }

    /// <summary>
    /// Steps to the next (or previous) row of the list, wrapping around; without a current hit, forward selects the first
    /// row and backward the last.
    /// </summary>
    /// <param name="backwards">Whether to step backwards.</param>
    /// <returns>The new current hit index, or -1 when there are no hits.</returns>
    public int Step(bool backwards)
    {
        if (_order.Count == 0)
        {
            return CurrentHitIndex = -1;
        }

        var row = CurrentDisplayIndex;
        row = row < 0
            ? (backwards ? _order.Count - 1 : 0)
            : (backwards ? (row == 0 ? _order.Count - 1 : row - 1) : (row + 1) % _order.Count);
        return CurrentHitIndex = _order[row];
    }

    /// <summary>
    /// Returns the hit closest to a page for "start from where I am" stepping: the first hit (in list order) on the page or
    /// after it in document order, else the first hit of the list.
    /// </summary>
    /// <param name="pageIndex">The page index.</param>
    /// <returns>The hit index, or -1 when there are no hits.</returns>
    public int FirstHitAtOrAfterPage(int pageIndex)
    {
        var best = -1;
        foreach (var hitIndex in _order)
        {
            var page = _hits[hitIndex].PageIndex;
            if (page >= pageIndex && (best < 0 || page < _hits[best].PageIndex))
            {
                best = hitIndex;
            }
        }

        return best >= 0 ? best : (_order.Count > 0 ? _order[0] : -1);
    }

    private void Reorder()
    {
        var order = new List<int>(_hits.Count);
        for (var i = 0; i < _hits.Count; i++)
        {
            order.Add(i);
        }

        // List.Sort is unstable: the hit index is the final tie-breaker, which keeps arrival order within a page.
        if (SortOrder == PdfSearchSortOrder.PageOrder)
        {
            order.Sort((a, b) =>
            {
                var byPage = _hits[a].PageIndex.CompareTo(_hits[b].PageIndex);
                return byPage != 0 ? byPage : a.CompareTo(b);
            });
        }
        else
        {
            order.Sort((a, b) =>
            {
                int pa = _hits[a].PageIndex, pb = _hits[b].PageIndex;
                if (pa != pb)
                {
                    var byCount = _hitsPerPage[pb].CompareTo(_hitsPerPage[pa]);
                    return byCount != 0 ? byCount : pa.CompareTo(pb);
                }

                return a.CompareTo(b);
            });
        }

        _order = order;
        _displayIndexOfHit = new int[_hits.Count];
        for (var row = 0; row < order.Count; row++)
        {
            _displayIndexOfHit[order[row]] = row;
        }
    }
}
