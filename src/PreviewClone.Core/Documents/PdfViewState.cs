using PreviewClone.Core.Abstractions.Pdf;

namespace PreviewClone.Core.Documents;

/// <summary>Ephemeral view state of a PDF document.</summary>
public sealed class PdfViewState : DocumentViewState
{
    private PdfLayoutMode _layoutMode = PdfLayoutMode.ContinuousScroll;
    private bool _useDarkAppearance;
    private bool _useLogicalPageNumbers = true;
    private string? _searchQuery;

    /// <inheritdoc />
    public override DocumentKind Kind => DocumentKind.Pdf;

    /// <summary>Gets or sets the page layout.</summary>
    public PdfLayoutMode LayoutMode
    {
        get => _layoutMode;
        set => SetProperty(ref _layoutMode, value);
    }

    /// <summary>
    /// Gets or sets the per-document Dark Appearance toggle (Milestone 2 rendering). Never persisted; print, export and
    /// clipboard pipelines ignore it (see <see cref="ShouldApplyDarkAppearance"/>).
    /// </summary>
    public bool UseDarkAppearance
    {
        get => _useDarkAppearance;
        set => SetProperty(ref _useDarkAppearance, value);
    }

    /// <summary>Gets or sets a value indicating whether page numbers are shown as logical labels (e.g. Roman numerals).</summary>
    public bool UseLogicalPageNumbers
    {
        get => _useLogicalPageNumbers;
        set => SetProperty(ref _useLogicalPageNumbers, value);
    }

    /// <summary>Gets the Back/Forward internal hyperlink history.</summary>
    public NavigationStack<PdfDestination> NavigationHistory { get; } = new();

    /// <summary>Gets or sets the live search query, or <see langword="null"/> when search is closed.</summary>
    public string? SearchQuery
    {
        get => _searchQuery;
        set => SetProperty(ref _searchQuery, value);
    }

    /// <summary>
    /// Returns whether Dark Appearance applies to a render: only when enabled and only for
    /// <see cref="PdfRenderPurpose.Display"/> and <see cref="PdfRenderPurpose.Thumbnail"/>.
    /// </summary>
    /// <param name="purpose">The render purpose.</param>
    /// <returns>Whether to apply Dark Appearance.</returns>
    public bool ShouldApplyDarkAppearance(PdfRenderPurpose purpose) => UseDarkAppearance && purpose.AllowsDarkAppearance();
}
