using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Interop;

namespace PreviewClone.Pdf.Engine;

internal sealed unsafe partial class NativeDocument
{
    /// <summary>The largest page side PDF viewers accept (ISO 32000-1 Annex C: 14 400 user units).</summary>
    public const double MaxPageSidePoints = 14_400;

    /// <summary>
    /// Appends a page that shows one bitmap filling the whole page (<c>FPDFImageObj_SetBitmap</c>). PDFium stores the
    /// samples as an image XObject (an /SMask is added for a bitmap with alpha) and Flate-compresses it on save.
    /// </summary>
    /// <param name="bitmap">The samples in a PDFium bitmap format.</param>
    /// <param name="pageSizePoints">The page size in points.</param>
    public void AppendImagePage(PdfiumBitmapData bitmap, SizeD pageSizePoints)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        EnsureAlive();
        InvalidatePages();
        var page = PdfiumNative.FPDFPage_New(Handle, PageCount, pageSizePoints.Width, pageSizePoints.Height);
        if (page == 0)
        {
            throw new InvalidOperationException("PDFium could not create the page.");
        }

        nint image = 0;
        nint native = 0;
        try
        {
            image = PdfiumNative.FPDFPageObj_NewImageObj(Handle);
            if (image == 0)
            {
                throw new InvalidOperationException("PDFium could not create the image object.");
            }

            fixed (byte* scan0 = bitmap.Pixels)
            {
                native = PdfiumNative.FPDFBitmap_CreateEx(bitmap.Width, bitmap.Height, bitmap.Format, scan0, bitmap.Stride);
                if (native == 0)
                {
                    throw new OutOfMemoryException("PDFium could not create the image bitmap.");
                }

                if (PdfiumNative.FPDFImageObj_SetBitmap(&page, 1, image, native) == 0)
                {
                    throw new InvalidOperationException("PDFium could not encode the image.");
                }
            }

            // Image space is the unit square; scale it to the page.
            if (PdfiumNative.FPDFImageObj_SetMatrix(image, pageSizePoints.Width, 0, 0, pageSizePoints.Height, 0, 0) == 0)
            {
                throw new InvalidOperationException("PDFium could not place the image.");
            }

            var inserted = PdfiumNative.FPDFPage_InsertObject(page, image);
            image = 0; // owned by the page on success, freed by PDFium on failure
            if (inserted == 0)
            {
                throw new InvalidOperationException("PDFium could not add the image to the page.");
            }

            if (PdfiumNative.FPDFPage_GenerateContent(page) == 0)
            {
                throw new InvalidOperationException("PDFium could not generate the page content.");
            }
        }
        finally
        {
            if (native != 0)
            {
                PdfiumNative.FPDFBitmap_Destroy(native);
            }

            if (image != 0)
            {
                PdfiumNative.FPDFPageObj_Destroy(image);
            }

            PdfiumNative.FPDF_ClosePage(page);
        }
    }

    /// <summary>Appends <paramref name="count"/> empty pages.</summary>
    /// <param name="sizePoints">The page size in points.</param>
    /// <param name="count">The number of pages.</param>
    public void AppendBlankPages(SizeD sizePoints, int count)
    {
        for (var i = 0; i < count; i++)
        {
            InsertBlankPage(PageCount, sizePoints);
        }
    }
}

/// <summary>Bitmap samples laid out for <c>FPDFBitmap_CreateEx</c>.</summary>
/// <param name="Width">The width in pixels.</param>
/// <param name="Height">The height in pixels.</param>
/// <param name="Format">The <c>FPDFBitmap_*</c> format.</param>
/// <param name="Stride">The row pitch in bytes (a multiple of 4).</param>
/// <param name="Pixels">The samples.</param>
internal sealed record PdfiumBitmapData(int Width, int Height, int Format, int Stride, byte[] Pixels);
