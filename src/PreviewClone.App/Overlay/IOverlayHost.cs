using Microsoft.UI.Xaml;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.App.Overlay;

/// <summary>
/// What the canvas host exposes to an <see cref="IOverlayPresenter"/>: the displayed document, its live viewport and
/// screen ↔ document mappers for every displayed page (PDF) or the image.
/// </summary>
/// <remarks>Screen coordinates are physical pixels relative to the canvas' top-left corner; divide by
/// <see cref="RasterizationScale"/> for XAML DIPs.</remarks>
public interface IOverlayHost
{
    /// <summary>Gets the document shown on the canvas, or <see langword="null"/>.</summary>
    PreviewDocument? Document { get; }

    /// <summary>Gets the live viewport of <see cref="Document"/>, or <see langword="null"/>.</summary>
    ViewportTransform? Viewport { get; }

    /// <summary>Gets the display rasterization scale (physical pixels per DIP).</summary>
    double RasterizationScale { get; }

    /// <summary>Gets the XAML root of the canvas (for flyouts the presenter opens).</summary>
    XamlRoot? XamlRoot { get; }

    /// <summary>Gets the pages currently displayed (PDF), or <c>[0]</c> for an image, or empty.</summary>
    IReadOnlyList<int> DisplayedPageIndices { get; }

    /// <summary>
    /// Returns the mapper for a PDF page (<see cref="PdfCoordinateMapper"/>) or the image
    /// (<see cref="ImageCoordinateMapper"/>, any index), or <see langword="null"/> when the page is not laid out.
    /// </summary>
    /// <param name="pageIndex">The page index (ignored for images).</param>
    /// <returns>The mapper.</returns>
    IDocumentCoordinateMapper? GetMapper(int pageIndex);

    /// <summary>Returns the PDF page under a screen point, <c>0</c> on an image, or <see langword="null"/>.</summary>
    /// <param name="screenPoint">The point in canvas physical pixels.</param>
    /// <returns>The page index.</returns>
    int? HitTestPage(PointD screenPoint);

    /// <summary>Asks the canvas to re-render (coalesced; safe from any thread).</summary>
    void RequestRender();

    /// <summary>
    /// Gets the element whose bubbling pointer and key events the presenter observes (the canvas host itself, so input that
    /// reaches either the scroller content or the overlay layer is seen once).
    /// </summary>
    UIElement? InputElement { get; }

    /// <summary>Routes pointer input to the overlay layer (a tool or an inline editor is active) or to scrolling.</summary>
    /// <param name="active">Whether the overlay layer takes pointer input.</param>
    void SetOverlayInputActive(bool active);

    /// <summary>Sets the pointer cursor shown over the canvas, or restores the default.</summary>
    /// <param name="shape">The cursor, or <see langword="null"/> for the default arrow.</param>
    void SetCursor(Microsoft.UI.Input.InputSystemCursorShape? shape);

    /// <summary>Brings a page into view (reveal of an annotation from the sidebar).</summary>
    /// <param name="pageIndex">The page index.</param>
    void RevealPage(int pageIndex);
}
