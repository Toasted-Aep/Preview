using System.Collections.ObjectModel;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Documents;

/// <summary>The persistent content model of a PDF document.</summary>
public sealed class PdfDocState : MediaPayload
{
    private PdfSecurityInfo _security = PdfSecurityInfo.Unencrypted;
    private bool _hasLogicalPageLabels;

    /// <summary>Initializes an empty PDF state.</summary>
    public PdfDocState()
    {
    }

    /// <summary>Initializes a PDF state with an initial page order.</summary>
    /// <param name="pages">The pages in display order.</param>
    public PdfDocState(IEnumerable<PdfPageRef> pages)
    {
        ArgumentNullException.ThrowIfNull(pages);
        foreach (var page in pages)
        {
            PageOrder.Add(page);
        }
    }

    /// <inheritdoc />
    public override DocumentKind Kind => DocumentKind.Pdf;

    /// <summary>Gets the pages in display order.</summary>
    public ObservableCollection<PdfPageRef> PageOrder { get; } = [];

    /// <summary>
    /// Gets the crop boxes set by Crop (Ctrl+K) in this session, in PDF user space points, keyed by
    /// <see cref="PdfPageRef.Id"/>. A missing key means the page keeps the crop box of its geometry.
    /// </summary>
    public Dictionary<Guid, RectD> CropBoxes { get; } = [];

    /// <summary>Gets the staged (reversible) redactions.</summary>
    public ObservableCollection<RedactionRect> StagedRedactions { get; } = [];

    /// <summary>Gets the user bookmarks.</summary>
    public ObservableCollection<PdfBookmark> Bookmarks { get; } = [];

    /// <summary>Gets or sets the security state.</summary>
    public PdfSecurityInfo Security
    {
        get => _security;
        set => SetProperty(ref _security, value ?? throw new ArgumentNullException(nameof(value)));
    }

    /// <summary>Gets or sets a value indicating whether the document defines logical page labels (/PageLabels).</summary>
    public bool HasLogicalPageLabels
    {
        get => _hasLogicalPageLabels;
        set => SetProperty(ref _hasLogicalPageLabels, value);
    }

    /// <summary>Gets the number of pages.</summary>
    public int PageCount => PageOrder.Count;

    /// <summary>Returns the display index of the page with <paramref name="pageId"/>, or -1.</summary>
    /// <param name="pageId">The page identifier.</param>
    /// <returns>The zero-based index, or -1 when absent.</returns>
    public int IndexOfPage(Guid pageId)
    {
        for (var i = 0; i < PageOrder.Count; i++)
        {
            if (PageOrder[i].Id == pageId)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>Returns the page with <paramref name="pageId"/>, or <see langword="null"/>.</summary>
    /// <param name="pageId">The page identifier.</param>
    /// <returns>The page.</returns>
    public PdfPageRef? FindPage(Guid pageId)
    {
        var index = IndexOfPage(pageId);
        return index >= 0 ? PageOrder[index] : null;
    }

    /// <summary>
    /// Returns the display indices of the given pages in ascending order, ignoring identifiers that are not in the
    /// document.
    /// </summary>
    /// <param name="pageIds">The page identifiers.</param>
    /// <returns>The sorted indices.</returns>
    public IReadOnlyList<int> GetPageIndices(IEnumerable<Guid> pageIds)
    {
        ArgumentNullException.ThrowIfNull(pageIds);
        var wanted = pageIds as ISet<Guid> ?? new HashSet<Guid>(pageIds);
        var result = new List<int>();
        for (var i = 0; i < PageOrder.Count; i++)
        {
            if (wanted.Contains(PageOrder[i].Id))
            {
                result.Add(i);
            }
        }

        return result;
    }

    /// <summary>Returns the effective geometry of a page: its geometry with the session crop box applied, if any.</summary>
    /// <param name="page">The page.</param>
    /// <returns>The effective geometry.</returns>
    public PdfPageGeometry GetEffectiveGeometry(PdfPageRef page)
    {
        ArgumentNullException.ThrowIfNull(page);
        return CropBoxes.TryGetValue(page.Id, out var crop) ? page.Geometry.WithCropBox(crop) : page.Geometry;
    }
}
