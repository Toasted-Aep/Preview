using PreviewClone.Core.Documents;

namespace PreviewClone.App.ViewModels;

/// <summary>
/// On-demand page thumbnails for long PDFs (MILESTONES "PDF viewing": lazy page parsing). Short documents render every
/// thumbnail up front as before. Longer ones render only the thumbnails whose sidebar containers are realized (the visible
/// rows plus the list's small cache), most recently realized first, so opening a 2,000-page file neither parses every page
/// nor keeps 2,000 bitmaps alive; bitmaps of rows scrolled away are dropped and the thumbnail cache stays bounded.
/// </summary>
internal sealed partial class ShellViewModel
{
    /// <summary>PDFs with more pages than this render thumbnails only for realized sidebar rows.</summary>
    internal const int EagerThumbnailPageLimit = 48;

    /// <summary>The most page thumbnails kept in the cache of a long PDF (rows on screen are never evicted).</summary>
    internal const int MaxCachedPdfThumbnails = 192;

    private readonly Dictionary<ThumbnailItem, int> _realizedThumbnails = new(ReferenceEqualityComparer.Instance);
    private readonly List<ThumbnailItem> _thumbnailRequests = [];
    private bool _thumbnailPumpRunning;

    /// <summary>Gets a value indicating whether the active document renders its thumbnails on demand.</summary>
    internal bool UsesOnDemandThumbnails => _group is not { Items.Count: > 1 } && _document?.Payload is PdfDocState { PageCount: > EagerThumbnailPageLimit };

    /// <summary>Called when a Thumbnails or Contact Sheet container starts showing <paramref name="item"/>.</summary>
    /// <param name="item">The item.</param>
    public void OnThumbnailRealized(ThumbnailItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        _realizedThumbnails[item] = _realizedThumbnails.GetValueOrDefault(item) + 1;
        if (!UsesOnDemandThumbnails || item.Kind != ThumbnailKind.PdfPage || item.Image is not null)
        {
            return;
        }

        _thumbnailRequests.Remove(item);
        _thumbnailRequests.Add(item);
        if (!_thumbnailPumpRunning)
        {
            _ = PumpThumbnailRequestsAsync();
        }
    }

    /// <summary>Called when a container stops showing <paramref name="item"/> (scrolled away or the list was rebuilt).</summary>
    /// <param name="item">The item.</param>
    public void OnThumbnailRecycled(ThumbnailItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (_realizedThumbnails.TryGetValue(item, out var count) && count > 1)
        {
            _realizedThumbnails[item] = count - 1;
            return;
        }

        _realizedThumbnails.Remove(item);
        _thumbnailRequests.Remove(item);
        if (UsesOnDemandThumbnails && item.Kind == ThumbnailKind.PdfPage)
        {
            item.Image = null; // the bitmap stays in the bounded cache for quick reuse
        }
    }

    /// <summary>Returns the thumbnails a sidebar rebuild renders now: all of them, or only realized ones for long PDFs.</summary>
    /// <param name="items">The rebuilt items.</param>
    /// <returns>The items to render.</returns>
    private IReadOnlyList<ThumbnailItem> SelectThumbnailsToRender(IReadOnlyList<ThumbnailItem> items)
        => UsesOnDemandThumbnails ? items.Where(i => _realizedThumbnails.ContainsKey(i)).ToList() : items;

    /// <summary>Renders requested thumbnails one at a time (newest request first) while their rows are still realized.</summary>
    private async Task PumpThumbnailRequestsAsync()
    {
        _thumbnailPumpRunning = true;
        try
        {
            while (_thumbnailRequests.Count > 0)
            {
                var item = _thumbnailRequests[^1];
                _thumbnailRequests.RemoveAt(_thumbnailRequests.Count - 1);
                if (!_realizedThumbnails.ContainsKey(item) || item.Image is not null || !UsesOnDemandThumbnails)
                {
                    continue;
                }

                await RenderThumbnailsAsync(_document, _group, [item], _sidebarCts?.Token ?? CancellationToken.None).ConfigureAwait(true);
                TrimThumbnailCache();
            }
        }
        finally
        {
            _thumbnailPumpRunning = false;
        }
    }

    /// <summary>Keeps the thumbnail cache of a long PDF bounded, never evicting rows that are on screen.</summary>
    private void TrimThumbnailCache()
    {
        if (!UsesOnDemandThumbnails || _pdfThumbCache.Count <= MaxCachedPdfThumbnails)
        {
            return;
        }

        var onScreen = _realizedThumbnails.Keys.Select(t => t.Id).ToHashSet();
        foreach (var id in _pdfThumbCache.Keys.Where(id => !onScreen.Contains(id)).Take(_pdfThumbCache.Count - MaxCachedPdfThumbnails).ToList())
        {
            _pdfThumbCache.Remove(id);
        }
    }
}
