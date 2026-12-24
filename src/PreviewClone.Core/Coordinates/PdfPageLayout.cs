using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Coordinates;

/// <summary>The result of <see cref="PdfPageLayoutEngine.Compute"/>: page slots in view DIPs plus content size.</summary>
/// <remarks>
/// In <see cref="PdfLayoutMode.ContinuousScroll"/> every slot is distinct and displayed. In the paged modes
/// (<see cref="PdfLayoutMode.SinglePage"/>, <see cref="PdfLayoutMode.TwoPages"/>) only the current page/spread is
/// displayed; <see cref="Slots"/>[i] is where page i sits when its page/spread is the displayed one, so slots of
/// different spreads overlap.
/// </remarks>
public sealed class PdfPageLayout
{
    private readonly int[] _spreadOfPage;
    private readonly IReadOnlyList<int>[] _spreads;

    internal PdfPageLayout(
        PdfLayoutMode mode,
        IReadOnlyList<RectD> slots,
        SizeD contentSize,
        IReadOnlyList<int>[] spreads,
        int currentSpreadIndex,
        double margin)
    {
        Mode = mode;
        Slots = slots;
        ContentSize = contentSize;
        _spreads = spreads;
        CurrentSpreadIndex = currentSpreadIndex;
        Margin = margin;
        _spreadOfPage = new int[slots.Count];
        for (var s = 0; s < spreads.Length; s++)
        {
            foreach (var page in spreads[s])
            {
                _spreadOfPage[page] = s;
            }
        }

        VisiblePageIndices = mode == PdfLayoutMode.ContinuousScroll
            ? Enumerable.Range(0, slots.Count).ToArray()
            : spreads.Length == 0 ? [] : spreads[currentSpreadIndex];
    }

    /// <summary>Gets the layout mode.</summary>
    public PdfLayoutMode Mode { get; }

    /// <summary>Gets one slot per page, in view DIPs.</summary>
    public IReadOnlyList<RectD> Slots { get; }

    /// <summary>Gets the scrollable content size in view DIPs (including margins).</summary>
    public SizeD ContentSize { get; }

    /// <summary>Gets the pages that are displayed (all pages in continuous scroll).</summary>
    public IReadOnlyList<int> VisiblePageIndices { get; }

    /// <summary>
    /// Gets the index of the displayed spread (paged modes). In continuous scroll and single page every page is its
    /// own spread.
    /// </summary>
    public int CurrentSpreadIndex { get; }

    /// <summary>Gets the number of spreads (equals the page count except in <see cref="PdfLayoutMode.TwoPages"/>).</summary>
    public int SpreadCount => _spreads.Length;

    /// <summary>Gets the content margin used for the layout.</summary>
    public double Margin { get; }

    /// <summary>Returns the pages of a spread, left to right.</summary>
    /// <param name="spreadIndex">The spread index.</param>
    /// <returns>The page indices.</returns>
    public IReadOnlyList<int> GetSpreadPages(int spreadIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(spreadIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(spreadIndex, _spreads.Length);
        return _spreads[spreadIndex];
    }

    /// <summary>Returns the spread that contains <paramref name="pageIndex"/>.</summary>
    /// <param name="pageIndex">The page index.</param>
    /// <returns>The spread index.</returns>
    public int GetSpreadIndexOfPage(int pageIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(pageIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(pageIndex, _spreadOfPage.Length);
        return _spreadOfPage[pageIndex];
    }

    /// <summary>Returns the displayed page whose slot contains <paramref name="viewPoint"/>, or <see langword="null"/>.</summary>
    /// <param name="viewPoint">The point in view DIPs.</param>
    /// <returns>The page index.</returns>
    public int? HitTest(PointD viewPoint)
    {
        if (Mode == PdfLayoutMode.ContinuousScroll)
        {
            var candidate = FindFirstPageEndingAfter(viewPoint.Y);
            for (var i = candidate; i < Slots.Count && Slots[i].Top <= viewPoint.Y; i++)
            {
                if (Slots[i].Contains(viewPoint))
                {
                    return i;
                }
            }

            return null;
        }

        foreach (var page in VisiblePageIndices)
        {
            if (Slots[page].Contains(viewPoint))
            {
                return page;
            }
        }

        return null;
    }

    /// <summary>Returns the displayed pages whose slots intersect <paramref name="viewRect"/>, in page order.</summary>
    /// <param name="viewRect">The visible region in view DIPs.</param>
    /// <returns>The page indices.</returns>
    public IReadOnlyList<int> GetPagesInViewRect(RectD viewRect)
    {
        var rect = viewRect.Normalize();
        var result = new List<int>();
        if (Mode == PdfLayoutMode.ContinuousScroll)
        {
            for (var i = FindFirstPageEndingAfter(rect.Top); i < Slots.Count && Slots[i].Top < rect.Bottom; i++)
            {
                if (Slots[i].IntersectsWith(rect))
                {
                    result.Add(i);
                }
            }

            return result;
        }

        foreach (var page in VisiblePageIndices)
        {
            if (Slots[page].IntersectsWith(rect))
            {
                result.Add(page);
            }
        }

        return result;
    }

    /// <summary>
    /// Returns the vertical scroll offset (view DIPs) that brings the top of <paramref name="pageIndex"/> to the top
    /// of the viewport, leaving the margin above it (0 in paged modes).
    /// </summary>
    /// <param name="pageIndex">The page index.</param>
    /// <returns>The scroll offset.</returns>
    public double GetScrollOffsetForPage(int pageIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(pageIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(pageIndex, Slots.Count);
        return Mode == PdfLayoutMode.ContinuousScroll ? Math.Max(0, Slots[pageIndex].Top - Margin) : 0;
    }

    /// <summary>Returns the page that occupies the vertical view position <paramref name="y"/> (or the nearest one).</summary>
    /// <param name="y">The vertical position in view DIPs.</param>
    /// <returns>The page index, or -1 when there are no pages.</returns>
    public int GetPageAtVerticalOffset(double y)
    {
        if (Slots.Count == 0)
        {
            return -1;
        }

        if (Mode != PdfLayoutMode.ContinuousScroll)
        {
            return VisiblePageIndices[0];
        }

        return Math.Min(FindFirstPageEndingAfter(y), Slots.Count - 1);
    }

    /// <summary>Binary search: the first page whose bottom edge is at or below <paramref name="y"/>.</summary>
    private int FindFirstPageEndingAfter(double y)
    {
        int lo = 0, hi = Slots.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) >>> 1;
            if (Slots[mid].Bottom < y)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }
}
