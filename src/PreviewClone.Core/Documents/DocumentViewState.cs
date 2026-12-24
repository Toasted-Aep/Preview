using System.Collections.ObjectModel;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Documents;

/// <summary>
/// Ephemeral per-document view state (SPEC §10 state separation): never persisted, never part of the payload.
/// </summary>
public abstract class DocumentViewState : ObservableModel
{
    private int _activeIndex;
    private PointD _scrollOffset;

    /// <summary>Gets the document kind this view state belongs to.</summary>
    public abstract DocumentKind Kind { get; }

    /// <summary>Gets the canvas viewport (zoom, pan, rotation, rasterization scale).</summary>
    public ViewportTransform Viewport { get; } = new();

    /// <summary>Gets or sets the current page (PDF) or frame (image) index.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public int ActiveIndex
    {
        get => _activeIndex;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            SetProperty(ref _activeIndex, value);
        }
    }

    /// <summary>
    /// Gets the pages multi-selected in the thumbnail sidebar (<see cref="PdfPageRef.Id"/> values). Drives
    /// <c>BatchScope.SelectedPages</c>.
    /// </summary>
    public ObservableCollection<Guid> SelectedPageIds { get; } = [];

    /// <summary>Gets or sets the scroll offset of the canvas in view DIPs.</summary>
    public PointD ScrollOffset
    {
        get => _scrollOffset;
        set => SetProperty(ref _scrollOffset, value);
    }

    /// <summary>Creates the default view state for a document kind.</summary>
    /// <param name="kind">The document kind.</param>
    /// <returns>A new <see cref="PdfViewState"/>, <see cref="ImageViewState"/> or <see cref="Scene3DViewState"/>.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="kind"/> is unknown.</exception>
    public static DocumentViewState CreateFor(DocumentKind kind)
        => kind switch
        {
            DocumentKind.Pdf => new PdfViewState(),
            DocumentKind.Image => new ImageViewState(),
            DocumentKind.Scene3D => new Scene3DViewState(),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown document kind."),
        };

    /// <summary>Replaces the page selection.</summary>
    /// <param name="pageIds">The selected page identifiers (duplicates are ignored).</param>
    public void SetSelectedPages(IEnumerable<Guid> pageIds)
    {
        ArgumentNullException.ThrowIfNull(pageIds);
        var distinct = pageIds.Distinct().ToArray();
        SelectedPageIds.Clear();
        foreach (var id in distinct)
        {
            SelectedPageIds.Add(id);
        }
    }
}
