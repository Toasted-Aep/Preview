using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Coordinates;

/// <summary>
/// Maps PDF user space of one page (bottom-left origin, y-up, 72 pt/in, offset by the effective box origin,
/// rotated clockwise by <c>/Rotate</c> on display) to screen pixels and back.
/// </summary>
/// <remarks>
/// Pipeline: user space → <see cref="PdfPageGeometry.PageToDisplay"/> (display points) → scale into
/// <see cref="PageSlotInView"/> (view DIPs, from <see cref="PdfPageLayoutEngine"/>) →
/// <see cref="ViewportTransform.ViewToScreen"/> (screen pixels). The viewport is read on every call.
/// </remarks>
public sealed class PdfCoordinateMapper : IDocumentCoordinateMapper
{
    /// <summary>Initializes a new mapper.</summary>
    /// <param name="page">The page geometry.</param>
    /// <param name="pageSlotInView">Where the page's display rectangle sits in view DIPs.</param>
    /// <param name="viewport">The viewport transform.</param>
    /// <exception cref="ArgumentException">The page or the slot is empty.</exception>
    public PdfCoordinateMapper(PdfPageGeometry page, RectD pageSlotInView, ViewportTransform viewport)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(viewport);
        if (page.DisplaySizePoints.IsEmpty)
        {
            throw new ArgumentException("The page has an empty effective box.", nameof(page));
        }

        var slot = pageSlotInView.Normalize();
        if (slot.IsEmpty)
        {
            throw new ArgumentException("The page slot must have a positive size.", nameof(pageSlotInView));
        }

        Page = page;
        PageSlotInView = slot;
        Viewport = viewport;
        var display = page.DisplaySizePoints;
        DocumentToView = page.PageToDisplay
            * Matrix2D.CreateScale(slot.Width / display.Width, slot.Height / display.Height)
            * Matrix2D.CreateTranslation(slot.X, slot.Y);
    }

    /// <inheritdoc />
    public CoordinateSpaceKind Space => CoordinateSpaceKind.PdfPagePoints;

    /// <summary>Gets the page geometry.</summary>
    public PdfPageGeometry Page { get; }

    /// <summary>Gets the page slot in view DIPs.</summary>
    public RectD PageSlotInView { get; }

    /// <summary>Gets the viewport.</summary>
    public ViewportTransform Viewport { get; }

    /// <summary>Gets the transform from PDF user space to view DIPs (independent of the viewport).</summary>
    public Matrix2D DocumentToView { get; }

    /// <inheritdoc />
    public Matrix2D DocumentToScreen => DocumentToView * Viewport.ViewToScreen;

    /// <inheritdoc />
    public Matrix2D ScreenToDocument => DocumentToScreen.Invert();

    /// <summary>
    /// Gets the number of screen pixels per PDF point (horizontal display axis) at the current zoom; the render
    /// resolution to request from the PDF engine for crisp tiles.
    /// </summary>
    public double ScreenPixelsPerPoint => PageSlotInView.Width / Page.DisplaySizePoints.Width * Viewport.ScreenPixelsPerViewDip;

    /// <summary>Gets the page's display rectangle in screen pixels (bounding box when the canvas is rotated).</summary>
    public RectD PageBoundsOnScreen => Viewport.ViewToScreen.TransformBounds(PageSlotInView);

    /// <inheritdoc />
    public PointD ToScreen(PointD doc) => DocumentToScreen.Transform(doc);

    /// <inheritdoc />
    public PointD ToDocument(PointD screen) => ScreenToDocument.Transform(screen);

    /// <inheritdoc />
    public RectD ToScreen(RectD doc) => DocumentToScreen.TransformBounds(doc);

    /// <inheritdoc />
    public RectD ToDocument(RectD screen) => ScreenToDocument.TransformBounds(screen);

    /// <summary>Returns <see langword="true"/> when the screen point lies on the page's effective box.</summary>
    /// <param name="screen">The point in screen pixels.</param>
    /// <returns>Whether the point hits the page.</returns>
    public bool HitTest(PointD screen) => Page.EffectiveBox.Contains(ToDocument(screen));
}
