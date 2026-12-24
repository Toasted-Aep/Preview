using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Interop;

namespace PreviewClone.Pdf.Engine;

/// <summary>Lazy open support: cheap page facts that never load (content-parse) a page.</summary>
internal sealed unsafe partial class NativeDocument
{
    /// <summary>
    /// Gets how many times a page was loaded through <c>FPDF_LoadPage</c> (every load parses the page's content); lets tests
    /// prove that opening a long document touches only the pages it has to.
    /// </summary>
    public int PageLoadCount { get; private set; }

    /// <summary>
    /// Reads the displayed size of a page (its effective box after <c>/Rotate</c>) without loading the page:
    /// <c>FPDF_GetPageSizeByIndexF</c> builds the page from its dictionary but does not parse its content.
    /// </summary>
    /// <param name="index">The page index.</param>
    /// <param name="size">The size in points.</param>
    /// <returns>Whether PDFium could read the page dictionary.</returns>
    public bool TryReadDisplaySize(int index, out SizeD size)
    {
        EnsureIndex(index);
        FsSizeF native;
        if (PdfiumNative.FPDF_GetPageSizeByIndexF(Handle, index, &native) == 0)
        {
            size = default;
            return false;
        }

        size = new SizeD(native.Width, native.Height);
        return true;
    }

    /// <summary>
    /// Returns the geometry of a page found by the page-tree scan when PDFium agrees with it (same displayed size), or
    /// reads it through a full page load otherwise (also when the scan found no usable <c>/MediaBox</c>, so the derived
    /// box is exactly the one <see cref="ReadGeometry"/> computes).
    /// </summary>
    /// <param name="index">The page index.</param>
    /// <param name="scanned">The scanned geometry, if any.</param>
    /// <returns>The geometry, and whether the scanned page was confirmed (when not, nothing else the scan found for this
    /// page should be trusted either).</returns>
    public (PdfPageGeometry Geometry, bool Confirmed) ReadGeometryLazily(int index, PdfPageGeometry? scanned)
    {
        if (scanned is null || !TryReadDisplaySize(index, out var display))
        {
            return (ReadGeometry(index), false);
        }

        var expected = scanned.DisplaySizePoints;
        return Math.Abs(expected.Width - display.Width) <= 0.05 && Math.Abs(expected.Height - display.Height) <= 0.05
            ? (scanned, true)
            : (ReadGeometry(index), false);
    }
}
