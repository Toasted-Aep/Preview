using CommunityToolkit.Mvvm.ComponentModel;
using PreviewClone.Core.Abstractions.Pdf;

namespace PreviewClone.App.ViewModels;

/// <summary>
/// One row of the sidebar's Search Results list: the page, a one-line snippet with the match emphasised, and a marker for
/// hits found in recognised (Live Text) text.
/// </summary>
public sealed partial class SearchResultRow : ObservableObject
{
    private bool _isSelected;

    /// <summary>Initializes a new instance of the <see cref="SearchResultRow"/> class.</summary>
    /// <param name="hitIndex">The index of the hit in the search's result set.</param>
    /// <param name="hit">The hit.</param>
    /// <param name="pageCaption">The page label or number shown for the hit's page.</param>
    /// <param name="snippet">The snippet.</param>
    public SearchResultRow(int hitIndex, PdfSearchHit hit, string pageCaption, PdfSearchSnippet snippet)
    {
        ArgumentNullException.ThrowIfNull(hit);
        HitIndex = hitIndex;
        PageIndex = hit.PageIndex;
        PageCaption = "Page " + (pageCaption ?? string.Empty);
        Before = snippet.Before ?? string.Empty;
        Match = snippet.Match ?? string.Empty;
        After = snippet.After ?? string.Empty;
        IsLiveText = hit.Source == PdfSearchHitSource.LiveText;
        AccessibleName = PdfSearchSnippet.AccessibleName(pageCaption ?? string.Empty, snippet, hit.Source);
    }

    /// <summary>Gets the index of the hit in the result set.</summary>
    public int HitIndex { get; }

    /// <summary>Gets the zero-based page index of the hit.</summary>
    public int PageIndex { get; }

    /// <summary>Gets the page caption ("Page 4" or "Page iv").</summary>
    public string PageCaption { get; }

    /// <summary>Gets the snippet text before the match.</summary>
    public string Before { get; }

    /// <summary>Gets the matched text (shown bold).</summary>
    public string Match { get; }

    /// <summary>Gets the snippet text after the match.</summary>
    public string After { get; }

    /// <summary>Gets a value indicating whether the hit was found by Live Text OCR.</summary>
    public bool IsLiveText { get; }

    /// <summary>Gets the accessible name ("Page 4: …snippet…").</summary>
    public string AccessibleName { get; }

    /// <summary>Gets or sets a value indicating whether this is the current hit (accent row).</summary>
    public bool IsSelected { get => _isSelected; set => SetProperty(ref _isSelected, value); }

    /// <summary>Returns the accessible name (ListView items are announced through <see cref="object.ToString"/>).</summary>
    /// <returns>The name.</returns>
    public override string ToString() => AccessibleName;
}
