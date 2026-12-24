using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Overlay.Geometry;

/// <summary>Document facts the geometry builder needs to draw items.</summary>
/// <param name="Space">The document coordinate space (decides whether "up" is +Y or -Y).</param>
/// <param name="DocumentBounds">
/// The page's effective box (PDF) or the image rectangle, in document units; highlight masks dim this area. When
/// <see langword="null"/> the mask dims a large area around the spotlight instead.
/// </param>
public sealed record OverlayRenderContext(CoordinateSpaceKind Space, RectD? DocumentBounds = null)
{
    /// <summary>Gets a value indicating whether document space is y-up.</summary>
    public bool IsYAxisUp => Space == CoordinateSpaceKind.PdfPagePoints;

    /// <summary>Gets a value indicating whether staged redactions are drawn with their hatch (off for a "final" preview).</summary>
    public bool ShowRedactionHatch { get; init; } = true;

    /// <summary>
    /// Gets a value indicating whether the page underneath is shown in PDF Dark Appearance (M2). Text highlights then use
    /// the dark-aware fill and <see cref="OverlayBlendHint.Screen"/> blend described by <see cref="DarkAwareHighlight"/>.
    /// Never set it for Print, Export or Clipboard renders (dark appearance is display-only).
    /// </summary>
    public bool IsDarkAppearance { get; init; }

    /// <summary>Creates the context of a PDF page.</summary>
    /// <param name="page">The page geometry.</param>
    /// <returns>The context.</returns>
    public static OverlayRenderContext ForPdfPage(PdfPageGeometry page) => ForPdfPage(page, isDarkAppearance: false);

    /// <summary>Creates the context of a PDF page, optionally shown in Dark Appearance.</summary>
    /// <param name="page">The page geometry.</param>
    /// <param name="isDarkAppearance">Whether the page is displayed in Dark Appearance (<see cref="IsDarkAppearance"/>).</param>
    /// <returns>The context.</returns>
    public static OverlayRenderContext ForPdfPage(PdfPageGeometry page, bool isDarkAppearance)
    {
        ArgumentNullException.ThrowIfNull(page);
        return new OverlayRenderContext(CoordinateSpaceKind.PdfPagePoints, page.EffectiveBox) { IsDarkAppearance = isDarkAppearance };
    }

    /// <summary>Creates the context of an image.</summary>
    /// <param name="pixelWidth">The image width in pixels.</param>
    /// <param name="pixelHeight">The image height in pixels.</param>
    /// <returns>The context.</returns>
    public static OverlayRenderContext ForImage(int pixelWidth, int pixelHeight)
        => new(CoordinateSpaceKind.ImagePixels, new RectD(0, 0, pixelWidth, pixelHeight));
}
