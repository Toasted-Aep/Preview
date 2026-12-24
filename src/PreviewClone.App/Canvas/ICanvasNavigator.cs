using PreviewClone.Core.Geometry;

namespace PreviewClone.App.Canvas;

/// <summary>Zoom / navigation surface of the canvas used by the shell view model.</summary>
internal interface ICanvasNavigator
{
    /// <summary>Raised when the current page (the page at the viewport centre) changes.</summary>
    event EventHandler? CurrentPageChanged;

    /// <summary>Raised when the zoom factor changes.</summary>
    event EventHandler? ZoomChanged;

    /// <summary>Gets the zoom factor (1 = 100 %).</summary>
    double Zoom { get; }

    /// <summary>Gets the current page index.</summary>
    int CurrentPageIndex { get; }

    /// <summary>Gets a value indicating whether a renderer is attached.</summary>
    bool HasRenderer { get; }

    /// <summary>Zooms in one step about the viewport centre.</summary>
    void ZoomIn();

    /// <summary>Zooms out one step about the viewport centre.</summary>
    void ZoomOut();

    /// <summary>Zooms so the current page / image fits the viewport.</summary>
    void ZoomToFit();

    /// <summary>Zooms to 100 % honouring the 100 % scale preference.</summary>
    void ActualSize();

    /// <summary>Zooms to show <paramref name="viewRect"/> (view DIPs).</summary>
    /// <param name="viewRect">The rectangle.</param>
    void ZoomToRect(RectD viewRect);

    /// <summary>Scrolls page <paramref name="pageIndex"/> into view.</summary>
    /// <param name="pageIndex">The page index.</param>
    void GoToPage(int pageIndex);

    /// <summary>Shows PDF search hits on the canvas (empty clears them).</summary>
    /// <param name="hits">The hits.</param>
    /// <param name="current">The current hit index, or -1.</param>
    void SetSearchHits(IReadOnlyList<PreviewClone.Core.Abstractions.Pdf.PdfSearchHit> hits, int current);

    /// <summary>Scrolls a PDF search hit into view (showing its page first), centring it when it is outside the visible area.</summary>
    /// <param name="hit">The hit.</param>
    void RevealSearchHit(PreviewClone.Core.Abstractions.Pdf.PdfSearchHit hit) => GoToPage(hit.PageIndex);

    /// <summary>Rotates the view (not the document) by <paramref name="degrees"/>.</summary>
    /// <param name="degrees">The rotation delta.</param>
    void RotateView(double degrees);

    /// <summary>Forces the scene to be rebuilt (document content changed).</summary>
    void Invalidate();
}
