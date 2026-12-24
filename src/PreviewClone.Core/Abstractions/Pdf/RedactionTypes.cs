using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Abstractions.Pdf;

/// <summary>Options of a permanent redaction pass (M2-DESIGN §4).</summary>
/// <param name="RemoveText">Remove glyphs whose boxes intersect a redaction (partially covered text objects are rebuilt).</param>
/// <param name="ClipPaths">Remove paths fully inside a redaction and clip partially covered ones.</param>
/// <param name="ZeroImagePixels">Zero the image pixels under a redaction.</param>
/// <param name="Verify">Re-extract the redacted areas afterwards and report <see cref="RedactionReport.Verified"/>.</param>
public sealed record RedactionOptions(bool RemoveText = true, bool ClipPaths = true, bool ZeroImagePixels = true, bool Verify = true)
{
    /// <summary>Gets the default options (everything on).</summary>
    public static RedactionOptions Default { get; } = new();

    /// <summary>
    /// Gets the document's current page order (<c>PdfDocState.PageOrder</c> ids; position = handle page index), used to
    /// resolve <see cref="RedactionRect.PageId"/>. Required whenever redactions are passed.
    /// </summary>
    public IReadOnlyList<Guid>? PageOrder { get; init; }

    /// <summary>Resolves a redaction's page index through <see cref="PageOrder"/>.</summary>
    /// <param name="redaction">The redaction.</param>
    /// <returns>The page index, or −1 when the page is unknown.</returns>
    public int ResolvePageIndex(RedactionRect redaction)
    {
        ArgumentNullException.ThrowIfNull(redaction);
        if (PageOrder is null)
        {
            return -1;
        }

        for (var i = 0; i < PageOrder.Count; i++)
        {
            if (PageOrder[i] == redaction.PageId)
            {
                return i;
            }
        }

        return -1;
    }
}

/// <summary>What a redaction pass changed.</summary>
/// <param name="GlyphsRemoved">The number of glyphs removed.</param>
/// <param name="TextObjectsRebuilt">The number of partially covered text objects rebuilt.</param>
/// <param name="PathsRemoved">The number of path objects removed.</param>
/// <param name="PathsClipped">The number of path objects clipped.</param>
/// <param name="ImagesModified">The number of image objects whose pixels were zeroed.</param>
/// <param name="Warnings">Content that could not be scrubbed safely (painted over with black and reported).</param>
/// <param name="Verified">
/// Whether verification ran, found no remaining content under any redaction, and nothing in the rest of the file could hold a
/// copy of it that was neither removed nor searched.
/// </param>
public sealed record RedactionReport(int GlyphsRemoved, int TextObjectsRebuilt, int PathsRemoved, int PathsClipped, int ImagesModified, IReadOnlyList<string> Warnings, bool Verified)
{
    /// <summary>Gets an empty, verified report (nothing to redact).</summary>
    public static RedactionReport Empty { get; } = new(0, 0, 0, 0, 0, [], true);

    /// <summary>Gets the number of glyphs removed.</summary>
    public int GlyphsRemoved { get; init; } = RequireCount(GlyphsRemoved, nameof(GlyphsRemoved));

    /// <summary>Gets the number of text objects rebuilt.</summary>
    public int TextObjectsRebuilt { get; init; } = RequireCount(TextObjectsRebuilt, nameof(TextObjectsRebuilt));

    /// <summary>Gets the number of paths removed.</summary>
    public int PathsRemoved { get; init; } = RequireCount(PathsRemoved, nameof(PathsRemoved));

    /// <summary>Gets the number of paths clipped.</summary>
    public int PathsClipped { get; init; } = RequireCount(PathsClipped, nameof(PathsClipped));

    /// <summary>Gets the number of images modified.</summary>
    public int ImagesModified { get; init; } = RequireCount(ImagesModified, nameof(ImagesModified));

    /// <summary>Gets the warnings.</summary>
    /// <exception cref="ArgumentNullException">The value is null.</exception>
    public IReadOnlyList<string> Warnings { get; init; } = Warnings ?? throw new ArgumentNullException(nameof(Warnings));

    /// <summary>
    /// Gets a value indicating whether nothing is left under the redactions, whatever the rest of the file holds.
    /// <see cref="Verified"/> also needs the whole file to have been searched for copies of the removed text: when only this
    /// value is set, <see cref="Warnings"/> says what could not be searched.
    /// </summary>
    public bool AreasVerified { get; init; } = Verified;

    /// <summary>Gets a value indicating whether any warning was reported.</summary>
    public bool HasWarnings => Warnings.Count > 0;

    /// <summary>Combines two reports (per-page aggregation): counts and warnings add up; verified only if both are.</summary>
    /// <param name="other">The other report.</param>
    /// <returns>The combined report.</returns>
    public RedactionReport Combine(RedactionReport other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return new RedactionReport(
            GlyphsRemoved + other.GlyphsRemoved,
            TextObjectsRebuilt + other.TextObjectsRebuilt,
            PathsRemoved + other.PathsRemoved,
            PathsClipped + other.PathsClipped,
            ImagesModified + other.ImagesModified,
            [.. Warnings, .. other.Warnings],
            Verified && other.Verified)
        {
            AreasVerified = AreasVerified && other.AreasVerified,
        };
    }

    private static int RequireCount(int value, string name)
        => value >= 0 ? value : throw new ArgumentOutOfRangeException(name, value, "Counts must not be negative.");
}

/// <summary>
/// Permanently removes content under staged redactions (text, paths, image pixels, form XObject children) from an open
/// PDF. <see cref="RedactToFileAsync"/> is the save path: it redacts a private copy and writes it sanitized, so the open
/// document is never scrubbed and a failed write changes nothing. <see cref="ApplyAsync"/> scrubs the open document itself;
/// its caller must then save with <see cref="PdfSaveOptions.Sanitize"/> so no old content stream survives.
/// </summary>
public interface IPdfRedactionService
{
    /// <summary>Applies the redactions to the open document, page by page.</summary>
    /// <param name="handle">The open document.</param>
    /// <param name="redactions">The redactions (pages resolved through <see cref="RedactionOptions.PageOrder"/>).</param>
    /// <param name="options">The options.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns>The combined report.</returns>
    Task<RedactionReport> ApplyAsync(IPdfDocumentHandle handle, IReadOnlyList<RedactionRect> redactions, RedactionOptions options, CancellationToken ct = default);

    /// <summary>
    /// Redacts a private copy of the open document (with its current, unsaved state) and writes it to
    /// <paramref name="outputPath"/> as a sanitized single-revision file: removed annotations and everything only they
    /// reference, orphaned streams, page thumbnails and metadata strings that repeat redacted text are dropped. The open
    /// document is not modified; reload it from the written file afterwards.
    /// </summary>
    /// <param name="handle">The open document.</param>
    /// <param name="redactions">The redactions (pages resolved through <see cref="RedactionOptions.PageOrder"/>).</param>
    /// <param name="options">The options.</param>
    /// <param name="outputPath">The file to write (replaced atomically).</param>
    /// <param name="ct">A cancellation token. Cancelling leaves the open document and the target file unchanged.</param>
    /// <returns>The combined report, including checks made on the written bytes.</returns>
    Task<RedactionReport> RedactToFileAsync(IPdfDocumentHandle handle, IReadOnlyList<RedactionRect> redactions, RedactionOptions options, string outputPath, CancellationToken ct = default);
}
