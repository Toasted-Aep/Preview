using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Interop;

namespace PreviewClone.Pdf.Engine;

internal sealed unsafe partial class NativeDocument
{
    /// <summary>The largest tile edge (pixels) a single render may produce.</summary>
    public const int MaxRenderDimension = 32_768;

    /// <summary>The largest tile (bytes) a single render may produce.</summary>
    public const long MaxRenderBytes = 1L << 30;

    /// <summary>Opaque white (ARGB), the paper colour.</summary>
    private const uint PaperColor = 0xFFFFFFFF;

    /// <summary>
    /// Renders a page or a tile of it into a BGRA8 premultiplied buffer of exactly the tile size.
    /// </summary>
    /// <remarks>
    /// <para>The whole page maps onto <c>GetPagePixelSize(display size)</c> pixels (top-left origin, <c>/Rotate</c>
    /// applied); the tile selects a window of that image, so tiles of the same page and scale line up exactly.</para>
    /// <para><c>FPDF_RenderPageBitmapWithMatrix</c> first applies the page's display matrix onto
    /// <c>FX_RECT(0, 0, (int)width, (int)height)</c> (PDFium truncates the display size to integers) and then our matrix;
    /// <c>FPDF_FFLDraw</c> maps the page onto <c>(start, size)</c>. The matrix below therefore rescales the truncated
    /// rectangle to the full page pixel size and offsets it by the tile origin, which makes page content and form fields
    /// use the identical mapping.</para>
    /// <para>The page area is filled with opaque white paper before rendering, so every page pixel is opaque and the
    /// straight-alpha BGRA output of PDFium's AGG renderer equals its premultiplied form. Tile pixels outside the page
    /// stay transparent black (also valid premultiplied).</para>
    /// </remarks>
    /// <param name="request">The request.</param>
    /// <returns>The pixels.</returns>
    public ImageFrameBuffer Render(PdfRenderRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!double.IsFinite(request.PixelsPerPoint) || request.PixelsPerPoint <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(request), request.PixelsPerPoint, "PixelsPerPoint must be a positive finite number.");
        }

        var page = GetPage(request.PageIndex);
        double displayWidth = PdfiumNative.FPDF_GetPageWidthF(page);
        double displayHeight = PdfiumNative.FPDF_GetPageHeightF(page);
        var (pageWidthPx, pageHeightPx) = GetPagePixelSize(displayWidth, displayHeight, request.PixelsPerPoint);
        var tile = request.Tile ?? new PixelRect(0, 0, pageWidthPx, pageHeightPx);
        if (tile.Width <= 0 || tile.Height <= 0)
        {
            throw new ArgumentException("The tile must have a positive size.", nameof(request));
        }

        if (tile.Width > MaxRenderDimension || tile.Height > MaxRenderDimension || (long)tile.Width * tile.Height * 4 > MaxRenderBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(request), $"The requested tile ({tile.Width} x {tile.Height}) is too large; render it in smaller tiles.");
        }

        var stride = tile.Width * 4;
        var pixels = new byte[(long)stride * tile.Height];
        var flags = ToNativeFlags(request);
        fixed (byte* scan0 = pixels)
        {
            var bitmap = PdfiumNative.FPDFBitmap_CreateEx(tile.Width, tile.Height, PdfiumConstants.BitmapBgra, scan0, stride);
            if (bitmap == 0)
            {
                throw new OutOfMemoryException("PDFium could not create the render bitmap.");
            }

            try
            {
                var pageArea = new PixelRect(-tile.X, -tile.Y, pageWidthPx, pageHeightPx).Intersect(new PixelRect(0, 0, tile.Width, tile.Height));
                if (pageArea.IsEmpty)
                {
                    return CreateBuffer(tile, stride, pixels, request.PixelsPerPoint);
                }

                PdfiumNative.FPDFBitmap_FillRect(bitmap, pageArea.X, pageArea.Y, pageArea.Width, pageArea.Height, PaperColor);
                var truncatedWidth = Math.Max(1, (int)displayWidth);
                var truncatedHeight = Math.Max(1, (int)displayHeight);
                var matrix = new FsMatrix(
                    (float)((double)pageWidthPx / truncatedWidth),
                    0,
                    0,
                    (float)((double)pageHeightPx / truncatedHeight),
                    -tile.X,
                    -tile.Y);
                var clip = new FsRectF(0, 0, tile.Width, tile.Height);
                var hide = (request.Flags & (PdfRenderFlags.Annotations | PdfRenderFlags.HideOverlayMarkup)) == (PdfRenderFlags.Annotations | PdfRenderFlags.HideOverlayMarkup);
                if (!hide && (request.Flags & PdfRenderFlags.Annotations) != 0)
                {
                    ShowMissingTexts(request.PageIndex);
                }

                var hidden = hide ? HideOverlayMarkup(page) : [];
                try
                {
                    PdfiumNative.FPDF_RenderPageBitmapWithMatrix(bitmap, page, &matrix, &clip, flags);
                }
                finally
                {
                    RestoreAnnotationFlags(page, hidden);
                }

                if ((request.Flags & PdfRenderFlags.FormFields) != 0 && FormHandle != 0)
                {
                    PdfiumNative.FPDF_FFLDraw(FormHandle, bitmap, page, -tile.X, -tile.Y, pageWidthPx, pageHeightPx, 0, flags);
                }
            }
            finally
            {
                PdfiumNative.FPDFBitmap_Destroy(bitmap);
            }
        }

        return CreateBuffer(tile, stride, pixels, request.PixelsPerPoint);
    }

    /// <summary>
    /// Temporarily sets the Hidden flag on the markup annotations the overlay draws (managed subtypes except stamps).
    /// PDFium builds its annotation list per render, so the flags take effect immediately; they are restored right after.
    /// </summary>
    /// <param name="page">The page.</param>
    /// <returns>The annotation indices and their original flags.</returns>
    private static List<(int Index, int Flags)> HideOverlayMarkup(nint page)
    {
        var hidden = new List<(int Index, int Flags)>();
        var count = PdfiumNative.FPDFPage_GetAnnotCount(page);
        for (var i = 0; i < count; i++)
        {
            var annot = PdfiumNative.FPDFPage_GetAnnot(page, i);
            if (annot == 0)
            {
                continue;
            }

            try
            {
                var subtype = PdfiumNative.FPDFAnnot_GetSubtype(annot);
                // Stamps are painted by PDFium, except the signature stamps this app writes (the overlay paints those).
                if (IsManagedSubtype(subtype) && (subtype != PdfiumConstants.AnnotStamp || GetString(annot, AnnotationPrivateMarkers.Key) == AnnotationPrivateMarkers.Signature))
                {
                    HideAnnotation(annot, i, hidden);
                }
            }
            finally
            {
                PdfiumNative.FPDFPage_CloseAnnot(annot);
            }
        }

        return hidden;
    }

    private static void RestoreAnnotationFlags(nint page, List<(int Index, int Flags)> hidden)
    {
        foreach (var (index, flags) in hidden)
        {
            var annot = PdfiumNative.FPDFPage_GetAnnot(page, index);
            if (annot != 0)
            {
                PdfiumNative.FPDFAnnot_SetFlags(annot, flags);
                PdfiumNative.FPDFPage_CloseAnnot(annot);
            }
        }
    }

    /// <summary>Returns the pixel size of a whole page (same rule as <see cref="PdfRenderRequest.GetPagePixelSize"/>).</summary>
    /// <param name="displayWidth">The rotated page width in points.</param>
    /// <param name="displayHeight">The rotated page height in points.</param>
    /// <param name="pixelsPerPoint">The scale.</param>
    /// <returns>The size in pixels.</returns>
    internal static (int Width, int Height) GetPagePixelSize(double displayWidth, double displayHeight, double pixelsPerPoint)
        => (Math.Max(1, (int)Math.Ceiling((displayWidth * pixelsPerPoint) - 1e-6)),
            Math.Max(1, (int)Math.Ceiling((displayHeight * pixelsPerPoint) - 1e-6)));

    /// <summary>Maps engine-neutral flags to PDFium render flags.</summary>
    /// <param name="request">The request.</param>
    /// <returns>The <c>FPDF_*</c> flags.</returns>
    internal static int ToNativeFlags(PdfRenderRequest request)
    {
        var flags = 0;
        var f = request.Flags;
        if ((f & PdfRenderFlags.Annotations) != 0)
        {
            flags |= PdfiumConstants.Annot;
        }

        if ((f & PdfRenderFlags.LcdText) != 0)
        {
            flags |= PdfiumConstants.LcdText;
        }

        if ((f & PdfRenderFlags.Grayscale) != 0)
        {
            flags |= PdfiumConstants.Grayscale;
        }

        if ((f & PdfRenderFlags.NoSmoothText) != 0)
        {
            flags |= PdfiumConstants.RenderNoSmoothText;
        }

        if ((f & PdfRenderFlags.NoSmoothImage) != 0)
        {
            flags |= PdfiumConstants.RenderNoSmoothImage;
        }

        if ((f & PdfRenderFlags.NoSmoothPath) != 0)
        {
            flags |= PdfiumConstants.RenderNoSmoothPath;
        }

        if (request.Purpose == PdfRenderPurpose.Print)
        {
            flags |= PdfiumConstants.Printing;
        }

        return flags;
    }

    private static ImageFrameBuffer CreateBuffer(PixelRect tile, int stride, byte[] pixels, double pixelsPerPoint)
    {
        var dpi = 72.0 * pixelsPerPoint;
        return new ImageFrameBuffer(tile.Width, tile.Height, stride, PixelFormatKind.Bgra8Premultiplied, pixels, dpi, dpi);
    }
}
