using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Abstractions.Pdf;

/// <summary>Options for saving a PDF.</summary>
/// <param name="Incremental">Append changes as an incremental update.</param>
/// <param name="FlattenAnnotations">Flatten annotations into page content (Print → Save as PDF).</param>
/// <param name="Encryption">AES-256 encryption to apply (requires the QPDF security service), or <see langword="null"/>.</param>
/// <param name="Linearize">Linearize for fast web view (requires the QPDF security service).</param>
public sealed record PdfSaveOptions(bool Incremental = false, bool FlattenAnnotations = false, PdfEncryptionOptions? Encryption = null, bool Linearize = false)
{
    /// <summary>Gets the default options (full rewrite, editable annotations, no encryption).</summary>
    public static PdfSaveOptions Default { get; } = new();

    /// <summary>
    /// Gets a value indicating whether to write a sanitized full rewrite (M2 permanent redaction): never incremental, and no
    /// unreferenced objects (old content streams) survive in the output.
    /// </summary>
    public bool Sanitize { get; init; }

    /// <summary>
    /// Gets OCR text layers (PDF page points) to embed as invisible text (render mode 3, standard font, one positioned text
    /// object per word) so the written file is searchable (M3 Export › "Embed recognised text"). Applied to the written file
    /// only; the open document is unchanged. <see langword="null"/> or empty = none.
    /// </summary>
    public IReadOnlyList<TextLayer>? InvisibleText { get; init; }
}

/// <summary>
/// Lossless page-tree edits on an open PDF. Page indices refer to the handle's current page order; every method
/// mutates the open document (callers wrap them in undoable commands).
/// </summary>
public interface IPdfStructureEditor
{
    /// <summary>Reorders pages: page <c>newOrder[i]</c> (old index) moves to position <c>i</c>.</summary>
    /// <param name="handle">The document.</param>
    /// <param name="newOrder">A permutation of <c>0 … PageCount-1</c>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when the pages are reordered.</returns>
    Task ReorderPagesAsync(IPdfDocumentHandle handle, IReadOnlyList<int> newOrder, CancellationToken ct = default);

    /// <summary>Deletes pages.</summary>
    /// <param name="handle">The document.</param>
    /// <param name="pages">The page indices to delete.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when the pages are deleted.</returns>
    Task DeletePagesAsync(IPdfDocumentHandle handle, IReadOnlyList<int> pages, CancellationToken ct = default);

    /// <summary>Inserts a blank page.</summary>
    /// <param name="handle">The document.</param>
    /// <param name="index">The insertion index (0 … PageCount).</param>
    /// <param name="sizePoints">The page size in points.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when the page is inserted.</returns>
    Task InsertBlankPageAsync(IPdfDocumentHandle handle, int index, SizeD sizePoints, CancellationToken ct = default);

    /// <summary>Inserts pages from another PDF file.</summary>
    /// <param name="handle">The document.</param>
    /// <param name="index">The insertion index (0 … PageCount).</param>
    /// <param name="path">The source PDF.</param>
    /// <param name="pages">The source page indices, or <see langword="null"/> for all pages.</param>
    /// <param name="password">The source's open password, if encrypted.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The number of inserted pages.</returns>
    Task<int> InsertPagesFromFileAsync(IPdfDocumentHandle handle, int index, string path, IReadOnlyList<int>? pages, string? password, CancellationToken ct = default);

    /// <summary>Rotates pages by quarter turns (changes <c>/Rotate</c>).</summary>
    /// <param name="handle">The document.</param>
    /// <param name="pages">The page indices.</param>
    /// <param name="quarterTurnsClockwise">The quarter turns (negative = counter-clockwise).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when the pages are rotated.</returns>
    Task RotatePagesAsync(IPdfDocumentHandle handle, IReadOnlyList<int> pages, int quarterTurnsClockwise, CancellationToken ct = default);

    /// <summary>Sets or clears the <c>/CropBox</c> of pages (non-destructive crop).</summary>
    /// <param name="handle">The document.</param>
    /// <param name="pages">The page indices.</param>
    /// <param name="cropBoxPoints">The crop box in PDF user space, or <see langword="null"/> to clear it.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when the crop boxes are set.</returns>
    Task SetCropBoxAsync(IPdfDocumentHandle handle, IReadOnlyList<int> pages, RectD? cropBoxPoints, CancellationToken ct = default);

    /// <summary>Writes the given pages to a new PDF file.</summary>
    /// <param name="handle">The document.</param>
    /// <param name="pages">The page indices, in output order.</param>
    /// <param name="outputPath">The output file.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when the file is written.</returns>
    Task ExtractPagesAsync(IPdfDocumentHandle handle, IReadOnlyList<int> pages, string outputPath, CancellationToken ct = default);

    /// <summary>Replaces the markup annotations of a page with <paramref name="annotations"/>.</summary>
    /// <param name="handle">The document.</param>
    /// <param name="page">The page index.</param>
    /// <param name="annotations">The annotations to write.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when the annotations are written.</returns>
    Task WriteAnnotationsAsync(IPdfDocumentHandle handle, int page, IReadOnlyList<AnnotationRecord> annotations, CancellationToken ct = default);

    /// <summary>Saves the document.</summary>
    /// <param name="handle">The document.</param>
    /// <param name="outputPath">The output file (may be the source file; engines write atomically).</param>
    /// <param name="options">The save options.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when the file is written.</returns>
    Task SaveAsync(IPdfDocumentHandle handle, string outputPath, PdfSaveOptions options, CancellationToken ct = default);
}
