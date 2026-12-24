using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Abstractions.Pdf;

/// <summary>PDFium render flags.</summary>
[Flags]
public enum PdfRenderFlags
{
    /// <summary>No flags.</summary>
    None = 0,

    /// <summary>Render annotations.</summary>
    Annotations = 1 << 0,

    /// <summary>Use LCD-optimised text rendering.</summary>
    LcdText = 1 << 1,

    /// <summary>Render in grayscale.</summary>
    Grayscale = 1 << 2,

    /// <summary>Disable text anti-aliasing.</summary>
    NoSmoothText = 1 << 3,

    /// <summary>Disable image anti-aliasing.</summary>
    NoSmoothImage = 1 << 4,

    /// <summary>Disable path anti-aliasing.</summary>
    NoSmoothPath = 1 << 5,

    /// <summary>Render interactive form fields (FPDF_FFLDraw).</summary>
    FormFields = 1 << 6,

    /// <summary>
    /// With <see cref="Annotations"/>: skips the markup annotations the vector overlay draws itself (every subtype the
    /// engine imports into the overlay except stamps), so canvas tiles never paint them a second time.
    /// </summary>
    HideOverlayMarkup = 1 << 7,
}

/// <summary>Why a page is rendered. Dark Appearance applies only to <see cref="Display"/> and <see cref="Thumbnail"/>.</summary>
public enum PdfRenderPurpose
{
    /// <summary>On-screen canvas tiles.</summary>
    Display,

    /// <summary>Sidebar thumbnails.</summary>
    Thumbnail,

    /// <summary>Printing.</summary>
    Print,

    /// <summary>Export to an image or PDF.</summary>
    Export,

    /// <summary>Copy to the clipboard.</summary>
    Clipboard,
}

/// <summary>Helpers for <see cref="PdfRenderPurpose"/>.</summary>
public static class PdfRenderPurposeExtensions
{
    /// <summary>Returns whether Dark Appearance may be applied for this purpose (display and thumbnails only).</summary>
    /// <param name="purpose">The render purpose.</param>
    /// <returns>Whether Dark Appearance may be applied.</returns>
    public static bool AllowsDarkAppearance(this PdfRenderPurpose purpose)
        => purpose is PdfRenderPurpose.Display or PdfRenderPurpose.Thumbnail;
}

/// <summary>A page render request. The output is a BGRA8 premultiplied <c>ImageFrameBuffer</c>.</summary>
/// <param name="PageIndex">The zero-based page index.</param>
/// <param name="PixelsPerPoint">The scale: output pixels per PDF point (1 = 72 DPI).</param>
/// <param name="Tile">
/// The region to render, in pixels of the whole rotated page rendered at <paramref name="PixelsPerPoint"/> (top-left
/// origin), or <see langword="null"/> for the whole page.
/// </param>
/// <param name="Flags">The render flags.</param>
/// <param name="Purpose">The render purpose.</param>
public sealed record PdfRenderRequest(int PageIndex, double PixelsPerPoint, PixelRect? Tile, PdfRenderFlags Flags, PdfRenderPurpose Purpose)
{
    /// <summary>Gets the flags used for on-screen display (annotations, form fields).</summary>
    public const PdfRenderFlags DefaultDisplayFlags = PdfRenderFlags.Annotations | PdfRenderFlags.FormFields;

    /// <summary>Gets the flags for canvas tiles under the live markup overlay (display flags without overlay-drawn markup).</summary>
    public const PdfRenderFlags CanvasDisplayFlags = DefaultDisplayFlags | PdfRenderFlags.HideOverlayMarkup;

    /// <summary>Creates a whole-page request for display.</summary>
    /// <param name="pageIndex">The page index.</param>
    /// <param name="pixelsPerPoint">The scale.</param>
    /// <returns>The request.</returns>
    public static PdfRenderRequest ForDisplay(int pageIndex, double pixelsPerPoint)
        => new(pageIndex, pixelsPerPoint, null, DefaultDisplayFlags, PdfRenderPurpose.Display);

    /// <summary>Returns the output pixel size of a whole page with display size <paramref name="displaySizePoints"/>.</summary>
    /// <param name="displaySizePoints">The rotated page size in points.</param>
    /// <returns>The pixel width and height (at least 1×1).</returns>
    public (int Width, int Height) GetPagePixelSize(SizeD displaySizePoints)
        => (Math.Max(1, (int)Math.Ceiling((displaySizePoints.Width * PixelsPerPoint) - 1e-6)),
            Math.Max(1, (int)Math.Ceiling((displaySizePoints.Height * PixelsPerPoint) - 1e-6)));
}
