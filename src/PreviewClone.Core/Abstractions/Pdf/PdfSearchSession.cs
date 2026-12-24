using System.Collections.Specialized;
using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Abstractions.Pdf;

/// <summary>
/// Identifies one search hit across a re-run of the same search (after pages were moved, inserted or deleted): the page's
/// identity (<see cref="PdfPageRef.Id"/>), the character range on that page and where the hit was found.
/// </summary>
/// <param name="PageId">The identity of the hit's page.</param>
/// <param name="CharIndex">The first character of the hit on the page.</param>
/// <param name="CharCount">The number of characters of the hit.</param>
/// <param name="Source">Where the hit was found (page text or recognised text).</param>
public readonly record struct PdfSearchHitAnchor(Guid PageId, int CharIndex, int CharCount, PdfSearchHitSource Source)
{
    /// <summary>Creates the anchor of a hit.</summary>
    /// <param name="hit">The hit.</param>
    /// <param name="pageId">The identity of the hit's page.</param>
    /// <returns>The anchor.</returns>
    public static PdfSearchHitAnchor Of(PdfSearchHit hit, Guid pageId)
    {
        ArgumentNullException.ThrowIfNull(hit);
        return new PdfSearchHitAnchor(pageId, hit.CharIndex, hit.CharCount, hit.Source);
    }

    /// <summary>Returns whether a hit is the one this anchor identifies.</summary>
    /// <param name="hit">The hit.</param>
    /// <param name="pageId">The identity of the hit's page now, or <see langword="null"/> when unknown.</param>
    /// <returns>Whether it is the same hit.</returns>
    public bool Matches(PdfSearchHit hit, Guid? pageId)
    {
        ArgumentNullException.ThrowIfNull(hit);
        return pageId == PageId && hit.CharIndex == CharIndex && hit.CharCount == CharCount && hit.Source == Source;
    }
}

/// <summary>
/// The UI-independent state of one document's search for the sidebar's Search Results list: query and options, the results,
/// whether the list is shown, whether the search still runs, and the rules for running the same search again. A search is
/// re-run (<see cref="Restart"/>) when the searched content changed under it: pages were inserted, deleted or moved, the
/// document was reloaded (Revert To, Version History Restore, the reload after a redaction save) or staged redactions
/// changed. A re-run keeps what the user chose: the sort order, a dismissed list stays dismissed, and the current hit is
/// selected again when the re-run finds it (<see cref="RestoreAnchor"/>).
/// </summary>
public sealed class PdfSearchSession
{
    /// <summary>Initializes a new search.</summary>
    /// <param name="query">The query.</param>
    /// <param name="matchCase">Whether case must match.</param>
    /// <param name="wholeWord">Whether only whole words match.</param>
    /// <param name="sortOrder">The order of the results list.</param>
    public PdfSearchSession(string query, bool matchCase, bool wholeWord, PdfSearchSortOrder sortOrder = PdfSearchSortOrder.SearchRank)
    {
        ArgumentNullException.ThrowIfNull(query);
        Query = query;
        MatchCase = matchCase;
        WholeWord = wholeWord;
        Results = new PdfSearchResultSet(query, sortOrder);
    }

    /// <summary>Gets the query.</summary>
    public string Query { get; }

    /// <summary>Gets a value indicating whether case must match.</summary>
    public bool MatchCase { get; }

    /// <summary>Gets a value indicating whether only whole words match.</summary>
    public bool WholeWord { get; }

    /// <summary>Gets the results (hits, display order, current hit).</summary>
    public PdfSearchResultSet Results { get; }

    /// <summary>
    /// Gets or sets a value indicating whether the sidebar shows the results list (a new search shows it; choosing another
    /// sidebar view dismisses it while the hits stay on the canvas).
    /// </summary>
    public bool ShowsResults { get; set; } = true;

    /// <summary>Gets a value indicating whether the search is still running.</summary>
    public bool IsRunning { get; private set; } = true;

    /// <summary>Gets or sets a value indicating whether the search stopped at the hit limit.</summary>
    public bool Truncated { get; set; }

    /// <summary>
    /// Gets a value indicating whether the results no longer describe the document (the content was replaced or the search
    /// was interrupted): the same query then searches again instead of being treated as unchanged.
    /// </summary>
    public bool IsStale { get; private set; }

    /// <summary>Gets the anchor of the current hit, when it was selected with a known page identity.</summary>
    public PdfSearchHitAnchor? CurrentAnchor { get; private set; }

    /// <summary>Gets the anchor of the hit that was current before this re-run, until the re-run finds it or finishes.</summary>
    public PdfSearchHitAnchor? PendingAnchor { get; private set; }

    /// <summary>
    /// Returns whether a change of a PDF's page list (<see cref="PdfDocState.PageOrder"/>) invalidates search hits. Hits
    /// carry page indices and page text, so inserting, deleting, moving or swapping pages invalidates them; rotating or
    /// cropping a page replaces its entry with the same page (same identity and source), which changes neither, because hit
    /// rectangles are in page space.
    /// </summary>
    /// <param name="change">The change.</param>
    /// <returns>Whether the search must run again.</returns>
    public static bool InvalidatesHits(NotifyCollectionChangedEventArgs change)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (change.Action != NotifyCollectionChangedAction.Replace || change.OldItems is not { } oldItems
            || change.NewItems is not { } newItems || oldItems.Count != newItems.Count || change.OldStartingIndex != change.NewStartingIndex)
        {
            return true;
        }

        for (var i = 0; i < oldItems.Count; i++)
        {
            if (oldItems[i] is not PdfPageRef before || newItems[i] is not PdfPageRef after
                || before.Id != after.Id || before.SourcePageIndex != after.SourcePageIndex
                || !string.Equals(before.SourceFilePath, after.SourceFilePath, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Returns whether this search is the one for a query and options (a stale search never is).</summary>
    /// <param name="query">The query.</param>
    /// <param name="matchCase">Whether case must match.</param>
    /// <param name="wholeWord">Whether only whole words match.</param>
    /// <returns>Whether the query and options are this search's and its results are current.</returns>
    public bool Matches(string query, bool matchCase, bool wholeWord)
        => !IsStale && string.Equals(Query, query, StringComparison.Ordinal) && MatchCase == matchCase && WholeWord == wholeWord;

    /// <summary>Marks the search as finished (the hit that was current before a re-run is no longer looked for).</summary>
    public void Finish()
    {
        IsRunning = false;
        PendingAnchor = null;
    }

    /// <summary>Marks the results as no longer describing the document (see <see cref="IsStale"/>).</summary>
    public void MarkStale() => IsStale = true;

    /// <summary>
    /// Creates the re-run of this search: same query, options and sort order; the list stays shown or dismissed as it is;
    /// the current hit (or the one this search was still looking for) becomes the re-run's <see cref="PendingAnchor"/>.
    /// </summary>
    /// <returns>The new search (running, no results yet).</returns>
    public PdfSearchSession Restart() => new(Query, MatchCase, WholeWord, Results.SortOrder)
    {
        ShowsResults = ShowsResults,
        PendingAnchor = CurrentAnchor ?? PendingAnchor,
    };

    /// <summary>Makes a hit the current one (or clears it with -1) and remembers its anchor for a later re-run.</summary>
    /// <param name="hitIndex">The hit index, or -1.</param>
    /// <param name="pageId">The identity of the hit's page, or <see langword="null"/> when unknown.</param>
    /// <returns>Whether the index was valid.</returns>
    public bool Select(int hitIndex, Guid? pageId)
    {
        if (!Results.Select(hitIndex))
        {
            return false;
        }

        CurrentAnchor = Results.CurrentHit is { } hit && pageId is { } id ? PdfSearchHitAnchor.Of(hit, id) : null;
        PendingAnchor = null; // the user moved on
        return true;
    }

    /// <summary>
    /// Selects the hit that was current before this re-run when it is among the hits from <paramref name="firstHitIndex"/>
    /// on (the hits that just arrived). Does nothing when a hit is already current or nothing is pending.
    /// </summary>
    /// <param name="firstHitIndex">The first hit index to look at.</param>
    /// <param name="pageIdAt">Resolves a page index to the page's identity now (<see langword="null"/> when out of range).</param>
    /// <returns>The selected hit index, or -1.</returns>
    public int RestoreAnchor(int firstHitIndex, Func<int, Guid?> pageIdAt)
    {
        ArgumentNullException.ThrowIfNull(pageIdAt);
        if (PendingAnchor is not { } anchor || Results.CurrentHitIndex >= 0)
        {
            return -1;
        }

        var hits = Results.Hits;
        for (var i = Math.Max(0, firstHitIndex); i < hits.Count; i++)
        {
            if (anchor.Matches(hits[i], pageIdAt(hits[i].PageIndex)))
            {
                Results.Select(i);
                CurrentAnchor = anchor;
                PendingAnchor = null;
                return i;
            }
        }

        return -1;
    }
}
