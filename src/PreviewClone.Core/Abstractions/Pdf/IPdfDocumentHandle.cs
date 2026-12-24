using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Abstractions.Pdf;

/// <summary>
/// An open PDF document inside the PDF engine. All members are thread-safe (the engine marshals to its PDFium worker).
/// Page indices are zero-based positions in the document's current page order. Coordinates are PDF user space points.
/// </summary>
public interface IPdfDocumentHandle : IAsyncDisposable
{
    /// <summary>Gets the current number of pages.</summary>
    int PageCount { get; }

    /// <summary>Returns a page's boxes and rotation.</summary>
    /// <param name="pageIndex">The page index.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The geometry.</returns>
    Task<PdfPageGeometry> GetPageGeometryAsync(int pageIndex, CancellationToken ct = default);

    /// <summary>Returns a page's logical label, or <see langword="null"/> when the document defines none.</summary>
    /// <param name="pageIndex">The page index.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The label.</returns>
    Task<string?> GetPageLabelAsync(int pageIndex, CancellationToken ct = default);

    /// <summary>Renders a page (or a tile of it) to a BGRA8 premultiplied buffer.</summary>
    /// <param name="request">The render request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The pixels.</returns>
    Task<ImageFrameBuffer> RenderAsync(PdfRenderRequest request, CancellationToken ct = default);

    /// <summary>Returns the text of a page.</summary>
    /// <param name="pageIndex">The page index.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The text.</returns>
    Task<string> GetPageTextAsync(int pageIndex, CancellationToken ct = default);

    /// <summary>Searches the document text.</summary>
    /// <param name="query">The text to find.</param>
    /// <param name="options">The search options.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The hits in document order.</returns>
    Task<IReadOnlyList<PdfSearchHit>> SearchAsync(string query, PdfSearchOptions options, CancellationToken ct = default);

    /// <summary>Returns the document outline.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The top-level nodes (empty when there is no outline).</returns>
    Task<IReadOnlyList<PdfOutlineNode>> GetOutlineAsync(CancellationToken ct = default);

    /// <summary>Returns the links of a page.</summary>
    /// <param name="pageIndex">The page index.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The links.</returns>
    Task<IReadOnlyList<PdfLinkInfo>> GetLinksAsync(int pageIndex, CancellationToken ct = default);

    /// <summary>Returns the form field widgets of a page.</summary>
    /// <param name="pageIndex">The page index.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The fields.</returns>
    Task<IReadOnlyList<PdfFormFieldInfo>> GetFormFieldsAsync(int pageIndex, CancellationToken ct = default);

    /// <summary>Returns the markup annotations of a page (links and widgets excluded).</summary>
    /// <param name="pageIndex">The page index.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The annotations.</returns>
    Task<IReadOnlyList<AnnotationRecord>> GetAnnotationsAsync(int pageIndex, CancellationToken ct = default);

    /// <summary>Returns the security state.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The security information.</returns>
    Task<PdfSecurityInfo> GetSecurityAsync(CancellationToken ct = default);

    /// <summary>Returns the index of the text character at a point, or -1 when there is none.</summary>
    /// <param name="pageIndex">The page index.</param>
    /// <param name="point">The point in PDF user space.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The character index, or -1.</returns>
    Task<int> GetTextCharIndexAtAsync(int pageIndex, PointD point, CancellationToken ct = default);

    /// <summary>Returns the rectangles covering a character range (text selection highlight).</summary>
    /// <param name="pageIndex">The page index.</param>
    /// <param name="start">The first character index.</param>
    /// <param name="count">The number of characters.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The rectangles in PDF user space.</returns>
    Task<IReadOnlyList<RectD>> GetTextRectsAsync(int pageIndex, int start, int count, CancellationToken ct = default);

    /// <summary>
    /// Returns every image object on a page (recursing into form XObjects) with its rotated quad in page points and its
    /// <see cref="Color.ImageContentClass"/> from a ≤ 64×64 sample (M2 Dark Appearance), plus every qualifying chromatic
    /// filled path as a <see cref="Color.ImageContentClass.ChromaticFill"/> region with its exact outline, fill rule and clip
    /// bounds (M2-DESIGN §3 bucket 3, rules in <see cref="Color.ChromaticFillClassifier"/>). Results are in painting order
    /// and cached per page and document revision. The default implementation reports no regions; the PDF engine overrides it.
    /// </summary>
    /// <param name="pageIndex">The zero-based page index.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns>The image regions.</returns>
    Task<IReadOnlyList<PdfImageRegion>> GetImageRegionsAsync(int pageIndex, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<PdfImageRegion>>([]);

    /// <summary>
    /// Gets the open password the document was opened with, or <see langword="null"/>. A file the document is saved to keeps
    /// its encryption, so re-opening it after a save (redaction reload, revert) needs the same password. The default
    /// implementation reports none.
    /// </summary>
    string? OpenPassword => null;

    /// <summary>
    /// Gets the document's mutation counter: it advances on every engine-side edit (form values, image replacement, alt text,
    /// page edits), so caches keyed by page (text layers, image-object lists) can be invalidated. The default implementation
    /// reports 0 (never changes).
    /// </summary>
    long Revision => 0;
}
