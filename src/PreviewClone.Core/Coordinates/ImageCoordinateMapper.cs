using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Coordinates;

/// <summary>
/// Maps image pixel coordinates (top-left origin, y-down, EXIF-normalised physical pixels; pixel (x, y) covers
/// <c>[x, x+1) × [y, y+1)</c>) to screen pixels and back.
/// </summary>
public sealed class ImageCoordinateMapper : IDocumentCoordinateMapper
{
    /// <summary>Initializes a new mapper.</summary>
    /// <param name="pixelWidth">The normalised image width in pixels.</param>
    /// <param name="pixelHeight">The normalised image height in pixels.</param>
    /// <param name="placementInView">Where the whole image sits in view DIPs.</param>
    /// <param name="viewport">The viewport transform.</param>
    /// <exception cref="ArgumentOutOfRangeException">A dimension is not positive.</exception>
    /// <exception cref="ArgumentException">The placement is empty.</exception>
    public ImageCoordinateMapper(int pixelWidth, int pixelHeight, RectD placementInView, ViewportTransform viewport)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pixelWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pixelHeight);
        ArgumentNullException.ThrowIfNull(viewport);
        var placement = placementInView.Normalize();
        if (placement.IsEmpty)
        {
            throw new ArgumentException("The image placement must have a positive size.", nameof(placementInView));
        }

        PixelWidth = pixelWidth;
        PixelHeight = pixelHeight;
        PlacementInView = placement;
        Viewport = viewport;
        DocumentToView = Matrix2D.CreateScale(placement.Width / pixelWidth, placement.Height / pixelHeight)
            * Matrix2D.CreateTranslation(placement.X, placement.Y);
    }

    /// <inheritdoc />
    public CoordinateSpaceKind Space => CoordinateSpaceKind.ImagePixels;

    /// <summary>Gets the image width in pixels.</summary>
    public int PixelWidth { get; }

    /// <summary>Gets the image height in pixels.</summary>
    public int PixelHeight { get; }

    /// <summary>Gets the image placement in view DIPs.</summary>
    public RectD PlacementInView { get; }

    /// <summary>Gets the viewport.</summary>
    public ViewportTransform Viewport { get; }

    /// <summary>Gets the transform from image pixels to view DIPs (independent of the viewport).</summary>
    public Matrix2D DocumentToView { get; }

    /// <inheritdoc />
    public Matrix2D DocumentToScreen => DocumentToView * Viewport.ViewToScreen;

    /// <inheritdoc />
    public Matrix2D ScreenToDocument => DocumentToScreen.Invert();

    /// <summary>Gets the number of screen pixels per image pixel (horizontal axis) at the current zoom.</summary>
    public double ScreenPixelsPerImagePixel => PlacementInView.Width / PixelWidth * Viewport.ScreenPixelsPerViewDip;

    /// <inheritdoc />
    public PointD ToScreen(PointD doc) => DocumentToScreen.Transform(doc);

    /// <inheritdoc />
    public PointD ToDocument(PointD screen) => ScreenToDocument.Transform(screen);

    /// <inheritdoc />
    public RectD ToScreen(RectD doc) => DocumentToScreen.TransformBounds(doc);

    /// <inheritdoc />
    public RectD ToDocument(RectD screen) => ScreenToDocument.TransformBounds(screen);

    /// <summary>
    /// Returns the image pixel under a screen point, or <see langword="null"/> when the point is outside the image.
    /// </summary>
    /// <param name="screen">The point in screen pixels.</param>
    /// <returns>The pixel column and row.</returns>
    public (int X, int Y)? PixelAt(PointD screen)
    {
        var p = ToDocument(screen);
        var x = (int)Math.Floor(p.X);
        var y = (int)Math.Floor(p.Y);
        return x >= 0 && y >= 0 && x < PixelWidth && y < PixelHeight ? (x, y) : null;
    }

    /// <summary>Converts a screen rectangle to the covering pixel rectangle, clipped to the image.</summary>
    /// <param name="screen">The rectangle in screen pixels.</param>
    /// <returns>The clipped pixel rectangle (possibly empty).</returns>
    public PixelRect ToPixelRect(RectD screen)
        => PixelRect.FromRectOutward(ToDocument(screen)).Intersect(new PixelRect(0, 0, PixelWidth, PixelHeight));
}
