using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Abstractions.Pdf;

/// <summary>Creates new PDF files (image → PDF export, Export as PDF, blank documents).</summary>
public interface IPdfDocumentFactory
{
    /// <summary>Creates a PDF with one page per image; each page is sized to the image at <paramref name="dpi"/>.</summary>
    /// <param name="pages">The page images.</param>
    /// <param name="outputPath">The output file.</param>
    /// <param name="dpi">The resolution used to size pages (pixels per inch).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when the file is written.</returns>
    Task CreateFromImagesAsync(IReadOnlyList<ImageFrameBuffer> pages, string outputPath, double dpi, CancellationToken ct);

    /// <summary>Creates a PDF with blank pages.</summary>
    /// <param name="outputPath">The output file.</param>
    /// <param name="pageSizePoints">The page size in points.</param>
    /// <param name="pageCount">The number of pages (≥ 1).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when the file is written.</returns>
    Task CreateBlankAsync(string outputPath, SizeD pageSizePoints, int pageCount, CancellationToken ct);
}
