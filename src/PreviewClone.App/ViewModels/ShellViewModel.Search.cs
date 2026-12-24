using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PreviewClone.App.Ai;
using PreviewClone.App.Helpers;
using PreviewClone.Core.Abstractions.Overlay;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.Session;

namespace PreviewClone.App.ViewModels;

/// <summary>
/// Live full-text search with the sidebar's Search Results list (SPEC "live full-text search ranking/filtering the sidebar
/// with on-canvas hit highlights"; macOS Preview behaviour). Typing in the search box searches the active PDF after a short
/// pause: the search runs page batch by page batch off the UI thread (<see cref="PdfIncrementalSearch"/>), streams rows
/// into the list, and is cancelled and restarted when the query changes. Recognised (Live Text) text of scanned pages is
/// searched after the native text. Every document keeps its own search (query, results, current hit, sort order), so tabs
/// switch between independent searches. The list, next/previous stepping and the canvas emphasis share one current hit
/// (<see cref="PdfSearchResultSet"/>). The search runs again by itself when the searched content changes under it (pages
/// inserted, deleted or moved; the document reloaded by Revert To, Version History Restore or the reload after a redaction
/// save; staged redactions changed), keeping the dismissed/shown state of the list and the current hit
/// (<see cref="PdfSearchSession"/>). Hits under staged redaction boxes are never listed (<see cref="PdfSearchRedaction"/>).
/// </summary>
internal sealed partial class ShellViewModel
{
    /// <summary>The most hits one search collects.</summary>
    internal const int MaxSearchHits = 5000;

    /// <summary>The pause after the last keystroke before a live search starts.</summary>
    internal static readonly TimeSpan SearchDebounceDelay = TimeSpan.FromMilliseconds(200);

    private static readonly ObservableCollection<SearchResultRow> s_noSearchRows = [];

    private readonly ConditionalWeakTable<PreviewDocument, DocumentSearch> _searches = [];
    private DocumentSearch? _search;
    private PreviewDocument? _searchDocument;
    private PdfDocState? _searchPdf;
    private IOverlaySceneGraph? _searchOverlay;
    private CancellationTokenSource? _searchDebounce;
    private bool _syncingSearchText;
    private PdfSearchSortOrder _searchSortOrder = PdfSearchSortOrder.SearchRank;

    /// <summary>Raised when the Search Results rows were replaced or the current hit moved (the list re-syncs its selection).</summary>
    public event EventHandler? SearchResultsChanged;

    /// <summary>Raised when the active document's search finished (the result count is final and can be announced).</summary>
    public event EventHandler? SearchFinished;

    /// <summary>Gets the rows of the active document's Search Results list.</summary>
    public ObservableCollection<SearchResultRow> SearchResults => _search?.Rows ?? s_noSearchRows;

    /// <summary>Gets a value indicating whether the sidebar shows the Search Results list (a search is active on a PDF).</summary>
    public bool IsSearchResultsVisible => _search is { ShowsResults: true } && IsPdf;

    /// <summary>Gets a value indicating whether a search has been dismissed from the sidebar but is still active.</summary>
    public bool CanShowSearchResults => _search is { ShowsResults: false } && IsPdf;

    /// <summary>Gets a value indicating whether the active document's search is still running.</summary>
    public bool IsSearchRunning => _search?.IsRunning == true;

    /// <summary>Gets the Search Results header: "Searching… 12 results", "37 results", "No results".</summary>
    public string SearchResultsHeader => _search is { } search ? FormatHeader(search) : string.Empty;

    /// <summary>Gets the list row of the current hit, or -1.</summary>
    public int SelectedSearchResultIndex => _search?.Results.CurrentDisplayIndex ?? -1;

    /// <summary>Gets or sets the order of the Search Results list (remembered for later searches in this window).</summary>
    public PdfSearchSortOrder SearchSortOrder
    {
        get => _search?.Results.SortOrder ?? _searchSortOrder;
        set
        {
            _searchSortOrder = value;
            if (_search is { } search && _document is { } document && search.Results.SetSortOrder(value))
            {
                RebuildSearchRows(document, search);
                OnSearchStateChanged(rowsReplaced: true);
            }

            OnPropertyChanged();
        }
    }

    /// <summary>Formats a hit count ("1 result", "1,234 results").</summary>
    /// <param name="count">The count.</param>
    /// <returns>The text.</returns>
    internal static string FormatResultCount(int count)
        => count == 1 ? "1 result" : count.ToString("N0", CultureInfo.CurrentCulture) + " results";

    /// <summary>Makes a row's hit the current one and shows it on the canvas (list click, Enter or arrow keys).</summary>
    /// <param name="row">The row.</param>
    /// <param name="force">Whether to navigate even when the row is already current (a click on the selected row).</param>
    public void SelectSearchResult(SearchResultRow row, bool force = false)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (_search is not { } search || (!force && search.Results.CurrentHitIndex == row.HitIndex))
        {
            return;
        }

        NavigateToHit(search, row.HitIndex);
    }

    /// <summary>Hides the Search Results list (the search and its canvas highlights stay) so the chosen sidebar view shows.</summary>
    public void DismissSearchResults()
    {
        if (_search is { ShowsResults: true } search)
        {
            search.ShowsResults = false;
            OnSearchStateChanged(rowsReplaced: false);
        }
    }

    /// <summary>Shows the Search Results list of the active search again.</summary>
    public void ShowSearchResults()
    {
        if (_search is { ShowsResults: false } search)
        {
            search.ShowsResults = true;
            OnSearchStateChanged(rowsReplaced: false);
        }
    }

    /// <summary>Re-runs the active search (after Match Case / Whole Words changed).</summary>
    public void RestartSearch()
    {
        if (_document is { Kind: DocumentKind.Pdf } document && SearchText.Trim() is { Length: > 0 } query)
        {
            _searchDebounce?.Cancel();
            StartPdfSearch(document, query);
        }
    }

    private static string FormatHeader(DocumentSearch search)
    {
        var count = search.Results.Hits.Count;
        if (search.IsRunning)
        {
            return count == 0 ? "Searching…" : "Searching… " + FormatResultCount(count);
        }

        return count == 0 ? "No results" : FormatResultCount(count) + (search.Truncated ? " (limit reached)" : string.Empty);
    }

    private void InitializeSearch()
    {
        PropertyChanged += OnSearchTextPropertyChanged;
        ActiveDocumentChanged += (_, _) => OnSearchDocumentChanged();
        Session.PropertyChanged += OnSearchSessionPropertyChanged;
    }

    /// <summary>The status shown in the search options menu ("3 of 12", "Not found").</summary>
    private string ComputeSearchStatus()
    {
        if (_search is not { } search)
        {
            return string.Empty;
        }

        var count = search.Results.Hits.Count;
        if (count == 0)
        {
            return search.IsRunning ? "Searching…" : "Not found";
        }

        var row = search.Results.CurrentDisplayIndex;
        return row < 0 ? FormatResultCount(count) : string.Create(CultureInfo.CurrentCulture, $"{row + 1} of {count}");
    }

    private void OnSearchTextPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SearchText) && !_syncingSearchText)
        {
            ScheduleLiveSearch();
        }
    }

    private void OnSearchSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Choosing another sidebar view while results show dismisses the list (not a programmatic change on a tab switch).
        if (e.PropertyName == nameof(WindowSession.SidebarMode) && ReferenceEquals(_searchDocument, _document))
        {
            DismissSearchResults();
        }
    }

    /// <summary>Debounces live search: an empty box clears the search at once, a changed query searches after a pause.</summary>
    private void ScheduleLiveSearch()
    {
        _searchDebounce?.Cancel();
        _searchDebounce = null;
        if (_document is not { } document)
        {
            return;
        }

        var query = SearchText.Trim();
        if (query.Length == 0)
        {
            ClearSearch(document);
            return;
        }

        // Images are searched (Live Text) when Enter is pressed, as before; PDFs search while typing.
        if (document.Kind != DocumentKind.Pdf || _search?.Matches(query, SearchMatchCase, SearchWholeWord) == true)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _searchDebounce = cts;
        _ = DebounceSearchAsync(document, query, cts.Token);
    }

    private async Task DebounceSearchAsync(PreviewDocument document, string query, CancellationToken ct)
    {
        try
        {
            await Task.Delay(SearchDebounceDelay, ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (!ct.IsCancellationRequested && ReferenceEquals(document, _document) && !document.IsDisposed)
        {
            StartPdfSearch(document, query);
        }
    }

    /// <summary>Enter / Shift+Enter in the search box: searches when the query changed, then steps to the next/previous hit.</summary>
    private async Task StepSearchAsync(bool backwards)
    {
        var query = SearchText.Trim();
        if (_document is not { } document)
        {
            return;
        }

        if (query.Length == 0)
        {
            ClearSearch(document);
            return;
        }

        _searchDebounce?.Cancel();
        if (_search is not { } search || !search.Matches(query, SearchMatchCase, SearchWholeWord))
        {
            search = document.Kind == DocumentKind.Pdf ? StartPdfSearch(document, query) : StartLiveTextSearch(document, query);

            // As before, Enter on a new query goes to the first hit: wait until one is found (or the search ends).
            await Task.WhenAny(search.FirstResults.Task, search.Completion).ConfigureAwait(true);
            if (!ReferenceEquals(search, _search))
            {
                return;
            }
        }

        var previous = search.Results.CurrentHitIndex;
        NavigateToHit(search, search.Results.Step(backwards), previous);
    }

    private DocumentSearch StartPdfSearch(PreviewDocument document, string query, PdfSearchSession? rerunOf = null)
    {
        var search = BeginSearch(document, query, rerunOf);
        if (document.ViewState is PdfViewState view)
        {
            view.SearchQuery = query;
        }

        search.Completion = RunPdfSearchAsync(document, search);
        return search;
    }

    private DocumentSearch StartLiveTextSearch(PreviewDocument document, string query)
    {
        var search = BeginSearch(document, query);
        search.ShowsResults = false; // images show their hits on the canvas only
        search.Completion = RunLiveTextSearchAsync(document, search, imageFrame: Math.Max(0, document.ViewState.ActiveIndex));
        return search;
    }

    /// <summary>
    /// Starts a document's search, cancelling the one it replaces. A re-run (<paramref name="rerunOf"/>) keeps that search's
    /// query, options, sort order, dismissed/shown list and current hit (see <see cref="PdfSearchSession.Restart"/>).
    /// </summary>
    private DocumentSearch BeginSearch(PreviewDocument document, string query, PdfSearchSession? rerunOf = null)
    {
        if (_searches.TryGetValue(document, out var previous))
        {
            previous.Cancel();
        }

        var session = rerunOf?.Restart() ?? new PdfSearchSession(query, SearchMatchCase, SearchWholeWord, previous?.Results.SortOrder ?? _searchSortOrder);
        var search = new DocumentSearch(session) { RedactionSignature = RedactionTextFilter.Signature(document) };
        _searches.AddOrUpdate(document, search);
        if (ReferenceEquals(document, _document))
        {
            _search = search;
            Host?.Canvas?.SetSearchHits(search.Results.Hits, -1);
            OnSearchStateChanged(rowsReplaced: true);
        }

        return search;
    }

    private async Task RunPdfSearchAsync(PreviewDocument document, DocumentSearch search)
    {
        var ct = search.Token;
        try
        {
            if (_engines.GetPdfHandle(document) is { } handle)
            {
                var options = new PdfSearchOptions(search.MatchCase, search.WholeWord, MaxSearchHits);
                await foreach (var progress in handle.SearchIncrementallyAsync(search.Query, options, ct: ct).ConfigureAwait(true))
                {
                    search.Truncated = progress.ReachedMaxHits;
                    AddSearchHits(document, search, progress.Hits);
                }
            }

            await RunLiveTextSearchAsync(document, search, imageFrame: 0).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer query, a re-run, or the search was cleared.
        }
        catch (ObjectDisposedException)
        {
            // The engine handle went away under the search: the document closed, or its content was replaced (Revert To,
            // Version History Restore, the reload after a redaction save; the reload re-runs the search). What was found is
            // incomplete, so the search ends and the same query searches again when it is entered.
            if (!search.Token.IsCancellationRequested)
            {
                search.Session.MarkStale();
                FinishSearch(search);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Searching the document failed.");
            search.Session.MarkStale();
            FinishSearch(search);
        }
    }

    /// <summary>
    /// Adds hits found in recognised text (M3-DESIGN §3: "Search includes OCR text"): images search the shown frame, PDFs
    /// every page with a Live Text layer, skipping words a native hit already covers. Finishes the search.
    /// </summary>
    private async Task RunLiveTextSearchAsync(PreviewDocument document, DocumentSearch search, int imageFrame)
    {
        var ct = search.Token;
        try
        {
            if (Services.GetService<ITextLayerProvider>() is { } textLayers && _preferences.Current.LiveTextEnabled
                && document.Kind is DocumentKind.Image or DocumentKind.Pdf)
            {
                var native = search.Results.Hits.ToArray();
                var all = await Ai.OcrSearch.AppendAsync(textLayers, document, imageFrame, search.Query, search.MatchCase, search.WholeWord, native, _logger, ct).ConfigureAwait(true);
                ct.ThrowIfCancellationRequested();
                var known = new HashSet<PdfSearchHit>(native, ReferenceEqualityComparer.Instance);
                AddSearchHits(document, search, all.Where(h => !known.Contains(h)).ToList());
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }

        FinishSearch(search);
    }

    private void FinishSearch(DocumentSearch search)
    {
        if (search.Token.IsCancellationRequested)
        {
            return;
        }

        search.Session.Finish();
        search.FirstResults.TrySetResult();
        if (ReferenceEquals(search, _search))
        {
            OnSearchStateChanged(rowsReplaced: false);
            SearchFinished?.Invoke(this, EventArgs.Empty);
        }
    }

    private void AddSearchHits(PreviewDocument document, DocumentSearch search, IReadOnlyList<PdfSearchHit> hits)
    {
        if (search.Token.IsCancellationRequested)
        {
            return;
        }

        // Nothing under a staged redaction box is listed, and rows on pages with staged boxes show no context.
        hits = PdfSearchRedaction.Apply(hits, page => search.BoxesOnPage(document, page), search.Query, search.MatchCase);
        var replaced = false;
        if (hits.Count > 0)
        {
            var firstNew = search.Results.Hits.Count;
            var change = search.Results.Add(hits);
            if (change.IsReset)
            {
                RebuildSearchRows(document, search);
                replaced = true;
            }
            else
            {
                foreach (var insertion in change.Insertions)
                {
                    search.Rows.Insert(insertion.DisplayIndex, CreateSearchRow(document, search, insertion.HitIndex));
                }
            }

            // A re-run selects the hit that was current before, once it is found again (the canvas stays where it is).
            if (search.Session.RestoreAnchor(firstNew, page => PageIdAt(document, page)) is >= 0 and var restored)
            {
                SetRowSelected(search, restored, true);
            }

            search.FirstResults.TrySetResult();
        }

        if (ReferenceEquals(search, _search))
        {
            Host?.Canvas?.SetSearchHits(search.Results.Hits, search.Results.CurrentHitIndex);
            OnSearchStateChanged(replaced);
        }
    }

    private void RebuildSearchRows(PreviewDocument document, DocumentSearch search)
        => search.Rows = new ObservableCollection<SearchResultRow>(search.Results.DisplayOrder.Select(i => CreateSearchRow(document, search, i)));

    private SearchResultRow CreateSearchRow(PreviewDocument document, DocumentSearch search, int hitIndex)
    {
        var hit = search.Results.Hits[hitIndex];
        var caption = (hit.PageIndex + 1).ToString(CultureInfo.CurrentCulture);
        if (document.Payload is PdfDocState pdf && document.ViewState is PdfViewState { UseLogicalPageNumbers: true }
            && hit.PageIndex < pdf.PageCount && pdf.PageOrder[hit.PageIndex].Label is { Length: > 0 } label)
        {
            caption = label;
        }

        return new SearchResultRow(hitIndex, hit, caption, PdfSearchSnippet.From(hit, search.Query, search.MatchCase))
        {
            IsSelected = hitIndex == search.Results.CurrentHitIndex,
        };
    }

    /// <summary>Makes a hit current: list selection, canvas emphasis, page and navigation history follow.</summary>
    /// <param name="search">The search.</param>
    /// <param name="hitIndex">The hit, or -1 to keep the current one.</param>
    /// <param name="previousHit">The hit that was current before, when the caller already moved it (stepping).</param>
    private void NavigateToHit(DocumentSearch search, int hitIndex, int? previousHit = null)
    {
        var previous = previousHit ?? search.Results.CurrentHitIndex;
        if (hitIndex >= 0 && hitIndex < search.Results.Hits.Count)
        {
            var pageId = ReferenceEquals(search, _search) && _document is { } shown ? PageIdAt(shown, search.Results.Hits[hitIndex].PageIndex) : null;
            search.Session.Select(hitIndex, pageId);
        }

        SetRowSelected(search, previous, false);
        SetRowSelected(search, search.Results.CurrentHitIndex, true);
        if (search.Results.CurrentHit is { } hit && _document is { } document && ReferenceEquals(search, _search))
        {
            if (document.Payload is PdfDocState pdf && hit.PageIndex < pdf.PageCount)
            {
                if (document.ViewState is PdfViewState view && hit.PageIndex != CurrentPageIndex)
                {
                    if (!view.NavigationHistory.HasCurrent)
                    {
                        view.NavigationHistory.Push(new PdfDestination(CurrentPageIndex));
                    }

                    view.NavigationHistory.Push(new PdfDestination(hit.PageIndex));
                }

                Host?.Canvas?.RevealSearchHit(hit);
                CurrentPageIndex = hit.PageIndex;
                NotifyCommands();
            }

            Host?.Canvas?.SetSearchHits(search.Results.Hits, search.Results.CurrentHitIndex);
        }

        OnPropertyChanged(nameof(SearchStatus));
        OnPropertyChanged(nameof(SelectedSearchResultIndex));
        SearchResultsChanged?.Invoke(this, EventArgs.Empty);
    }

    private static void SetRowSelected(DocumentSearch search, int hitIndex, bool selected)
    {
        var row = search.Results.DisplayIndexOf(hitIndex);
        if (row >= 0 && row < search.Rows.Count && search.Rows[row].HitIndex == hitIndex)
        {
            search.Rows[row].IsSelected = selected;
        }
    }

    private void ClearSearch(PreviewDocument document)
    {
        _searchDebounce?.Cancel();
        if (_searches.TryGetValue(document, out var search))
        {
            search.Cancel();
            _searches.Remove(document);
        }

        if (document.ViewState is PdfViewState view)
        {
            view.SearchQuery = null;
        }

        if (ReferenceEquals(document, _document))
        {
            _search = null;
            Host?.Canvas?.SetSearchHits([], -1);
            OnSearchStateChanged(rowsReplaced: true);
        }
    }

    /// <summary>A tab switch: show the new document's own search (query, rows, current hit) and keep the others running.</summary>
    private void OnSearchDocumentChanged()
    {
        _searchDebounce?.Cancel();
        _searchDocument = _document;
        HookSearchDocument(_document);

        _search = _document is not null && _searches.TryGetValue(_document, out var search) ? search : null;
        if (_search is not null)
        {
            SearchMatchCase = _search.MatchCase;
            SearchWholeWord = _search.WholeWord;
        }

        _syncingSearchText = true;
        try
        {
            SearchText = _search?.Query ?? string.Empty;
        }
        finally
        {
            _syncingSearchText = false;
        }

        OnSearchStateChanged(rowsReplaced: true);

        // The canvas shows the new document after this event's other handlers ran: re-apply its hits then.
        var shown = _search;
        UiThread.Post(() =>
        {
            if (ReferenceEquals(shown, _search))
            {
                Host?.Canvas?.SetSearchHits(shown?.Results.Hits ?? (IReadOnlyList<PdfSearchHit>)[], shown?.Results.CurrentHitIndex ?? -1);
            }
        });
    }

    /// <summary>
    /// Follows the page list, staged redactions and overlay of the active document (only that document can be edited), so
    /// its search re-runs when they change. Called on a tab switch and when the document's payload is replaced.
    /// </summary>
    private void HookSearchDocument(PreviewDocument? document)
    {
        if (_searchPdf is { } oldPdf)
        {
            oldPdf.PageOrder.CollectionChanged -= OnSearchPageOrderChanged;
            oldPdf.StagedRedactions.CollectionChanged -= OnSearchStagedRedactionsChanged;
        }

        if (_searchOverlay is { } oldOverlay)
        {
            oldOverlay.Changed -= OnSearchOverlayChanged;
        }

        _searchPdf = document?.Payload as PdfDocState;
        _searchOverlay = _searchPdf is not null ? document!.Overlay : null;
        if (_searchPdf is { } pdf)
        {
            pdf.PageOrder.CollectionChanged += OnSearchPageOrderChanged;
            pdf.StagedRedactions.CollectionChanged += OnSearchStagedRedactionsChanged;
        }

        if (_searchOverlay is { } overlay)
        {
            overlay.Changed += OnSearchOverlayChanged;
        }
    }

    /// <summary>
    /// A document's payload was replaced in place (Revert To, Version History Restore, the reload after a redaction save):
    /// its hits, excerpts and page indices describe the old content, so its search runs again on the new content at once
    /// (keeping the dismissed/shown list and sort order). An image's Live Text search is cleared.
    /// </summary>
    /// <param name="document">The reloaded document.</param>
    private void OnSearchDocumentReloaded(PreviewDocument document)
    {
        if (ReferenceEquals(document, _searchDocument))
        {
            HookSearchDocument(document);
        }

        if (!_searches.TryGetValue(document, out var search))
        {
            return;
        }

        search.Session.MarkStale();
        if (ReferenceEquals(document, _document))
        {
            _searchDebounce?.Cancel();
        }

        if (document.Kind == DocumentKind.Pdf && !document.IsDisposed)
        {
            StartPdfSearch(document, search.Query, search.Session);
        }
        else
        {
            ClearSearch(document);
        }
    }

    private void OnSearchPageOrderChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // Pages were inserted, deleted or moved: hit page indices and texts are stale, so search again (debounced, like
        // typing). Rotating or cropping a page changes neither (hit rectangles are in page space).
        if (_search is not null && _document is { Kind: DocumentKind.Pdf } document && PdfSearchSession.InvalidatesHits(e))
        {
            ScheduleSearchRerun(document, onlyIfRedactionsChanged: false);
        }
    }

    private void OnSearchStagedRedactionsChanged(object? sender, NotifyCollectionChangedEventArgs e) => OnSearchRedactionsMayHaveChanged();

    private void OnSearchOverlayChanged(object? sender, EventArgs e) => OnSearchRedactionsMayHaveChanged();

    /// <summary>A staged redaction box was added, moved or removed: hits under the boxes and their excerpts change.</summary>
    private void OnSearchRedactionsMayHaveChanged()
    {
        if (!UiThread.HasAccess)
        {
            UiThread.Post(OnSearchRedactionsMayHaveChanged);
            return;
        }

        if (_search is { } search && _document is { Kind: DocumentKind.Pdf } document
            && !string.Equals(search.RedactionSignature, RedactionTextFilter.Signature(document), StringComparison.Ordinal))
        {
            ScheduleSearchRerun(document, onlyIfRedactionsChanged: true);
        }
    }

    /// <summary>Re-runs the active document's search after a pause (several page or overlay edits in a row run it once).</summary>
    private void ScheduleSearchRerun(PreviewDocument document, bool onlyIfRedactionsChanged)
    {
        _searchDebounce?.Cancel();
        var cts = new CancellationTokenSource();
        _searchDebounce = cts;
        _ = DebounceSearchRerunAsync(document, onlyIfRedactionsChanged, cts.Token);
    }

    private async Task DebounceSearchRerunAsync(PreviewDocument document, bool onlyIfRedactionsChanged, CancellationToken ct)
    {
        try
        {
            await Task.Delay(SearchDebounceDelay, ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (ct.IsCancellationRequested || !ReferenceEquals(document, _document) || document.IsDisposed || document.Kind != DocumentKind.Pdf
            || !_searches.TryGetValue(document, out var search))
        {
            return;
        }

        if (!search.Matches(SearchText.Trim(), SearchMatchCase, SearchWholeWord) && !search.Session.IsStale)
        {
            // The box holds another query by now (typed during the pause): search that instead.
            ScheduleLiveSearch();
            return;
        }

        if (onlyIfRedactionsChanged && string.Equals(search.RedactionSignature, RedactionTextFilter.Signature(document), StringComparison.Ordinal))
        {
            return; // already re-run (the reload after a redaction save re-runs at once)
        }

        StartPdfSearch(document, search.Query, search.Session);
    }

    private static Guid? PageIdAt(PreviewDocument document, int pageIndex)
        => document.Payload is PdfDocState pdf && (uint)pageIndex < (uint)pdf.PageCount ? pdf.PageOrder[pageIndex].Id : null;

    private void OnSearchStateChanged(bool rowsReplaced)
    {
        if (rowsReplaced)
        {
            OnPropertyChanged(nameof(SearchResults));
        }

        OnPropertyChanged(nameof(IsSearchResultsVisible));
        OnPropertyChanged(nameof(CanShowSearchResults));
        OnPropertyChanged(nameof(IsSidebarVisible));
        OnPropertyChanged(nameof(IsSearchRunning));
        OnPropertyChanged(nameof(SearchResultsHeader));
        OnPropertyChanged(nameof(SearchSortOrder));
        OnPropertyChanged(nameof(SearchStatus));
        OnPropertyChanged(nameof(SelectedSearchResultIndex));
        SearchResultsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The search state of one document: the UI-independent <see cref="PdfSearchSession"/> plus rows and cancellation.</summary>
    private sealed class DocumentSearch(PdfSearchSession session)
    {
        private readonly CancellationTokenSource _cts = new();
        private Dictionary<int, IReadOnlyList<RectD>>? _redactionBoxes;

        public PdfSearchSession Session { get; } = session;

        public string Query => Session.Query;

        public bool MatchCase => Session.MatchCase;

        public bool WholeWord => Session.WholeWord;

        public PdfSearchResultSet Results => Session.Results;

        public ObservableCollection<SearchResultRow> Rows { get; set; } = [];

        public bool IsRunning => Session.IsRunning;

        public bool ShowsResults
        {
            get => Session.ShowsResults;
            set => Session.ShowsResults = value;
        }

        public bool Truncated
        {
            get => Session.Truncated;
            set => Session.Truncated = value;
        }

        /// <summary>Gets or sets the staged redaction boxes of the document when the search started (see <see cref="RedactionTextFilter.Signature"/>).</summary>
        public string RedactionSignature { get; init; } = string.Empty;

        /// <summary>Completes when the first hits arrived or the search finished.</summary>
        public TaskCompletionSource FirstResults { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Completion { get; set; } = Task.CompletedTask;

        public CancellationToken Token => _cts.Token;

        public bool Matches(string query, bool matchCase, bool wholeWord) => Session.Matches(query, matchCase, wholeWord);

        /// <summary>Returns the staged redaction boxes of a page (cached for this search: a change of the boxes re-runs it).</summary>
        public IReadOnlyList<RectD> BoxesOnPage(PreviewDocument document, int pageIndex)
        {
            _redactionBoxes ??= [];
            if (!_redactionBoxes.TryGetValue(pageIndex, out var boxes))
            {
                boxes = RedactionTextFilter.BoxesForPage(document, pageIndex);
                _redactionBoxes[pageIndex] = boxes;
            }

            return boxes;
        }

        public void Cancel()
        {
            _cts.Cancel();
            FirstResults.TrySetCanceled();
        }
    }
}
