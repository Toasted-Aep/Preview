namespace PreviewClone.Core.Documents;

/// <summary>How PDF pages are arranged on the canvas.</summary>
public enum PdfLayoutMode
{
    /// <summary>All pages stacked vertically in one scrollable column.</summary>
    ContinuousScroll,

    /// <summary>One page at a time.</summary>
    SinglePage,

    /// <summary>One two-page spread at a time.</summary>
    TwoPages,
}
