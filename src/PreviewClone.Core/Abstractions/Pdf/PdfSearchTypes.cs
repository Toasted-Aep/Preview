namespace PreviewClone.Core.Abstractions.Pdf;

/// <summary>Where a search hit was found.</summary>
public enum PdfSearchHitSource
{
    /// <summary>The PDF's own text layer.</summary>
    Text = 0,

    /// <summary>Text recognised on a scanned page or image (Live Text OCR).</summary>
    LiveText = 1,
}

/// <summary>The order of the sidebar's Search Results list.</summary>
public enum PdfSearchSortOrder
{
    /// <summary>Pages with more hits first (ties in document order), each page's hits in the order they were found.</summary>
    SearchRank = 0,

    /// <summary>Document order: by page, then the order the hits were found on the page.</summary>
    PageOrder = 1,
}
