using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Abstractions.Export;

/// <summary>One entry of the Export dialog's Format list.</summary>
/// <param name="Id">The <see cref="WellKnownFormatIds"/> identifier.</param>
/// <param name="DisplayName">The display name.</param>
/// <param name="Extension">The default extension (lower-case, with a leading dot).</param>
/// <param name="Tier">Standard (always listed) or Extended (listed when Alt is held).</param>
/// <param name="SourceKinds">The document kinds that can be exported to this format.</param>
/// <param name="SupportsQuality">Whether the quality slider applies.</param>
/// <param name="SupportsAlpha">Whether the Alpha toggle applies.</param>
/// <param name="BitDepths">The selectable bit depths per channel.</param>
/// <param name="SupportsDpi">Whether a resolution can be set.</param>
/// <param name="IsPdf">Whether the target is PDF (filters and encryption apply).</param>
public sealed record ExportFormatInfo(
    string Id,
    string DisplayName,
    string Extension,
    CodecTier Tier,
    DocumentKind[] SourceKinds,
    bool SupportsQuality,
    bool SupportsAlpha,
    int[] BitDepths,
    bool SupportsDpi,
    bool IsPdf);

/// <summary>PDF export filters (Quartz-filter equivalents). Only <see cref="None"/> is implemented in Milestone 1.</summary>
public enum PdfExportFilter
{
    /// <summary>No filter.</summary>
    None,

    /// <summary>Downsample and recompress images.</summary>
    ReduceFileSize,

    /// <summary>Convert to black and white.</summary>
    BlackAndWhite,

    /// <summary>Sepia tone.</summary>
    Sepia,

    /// <summary>Blue tone.</summary>
    BlueTone,

    /// <summary>Lighten.</summary>
    Lightness,

    /// <summary>PDF/X-3 conformance.</summary>
    PdfX3,
}

/// <summary>What to do when a batch output file already exists.</summary>
public enum FileNameConflictPolicy
{
    /// <summary>Append " (2)", " (3)", ... to the file name.</summary>
    AppendNumber,

    /// <summary>Replace the existing file.</summary>
    Overwrite,

    /// <summary>Skip the document.</summary>
    Skip,
}

/// <summary>A single export job.</summary>
/// <param name="Document">The document to export.</param>
/// <param name="FormatId">The target format identifier.</param>
/// <param name="OutputPath">The output file.</param>
/// <param name="Quality">The quality in [0, 1] for lossy formats.</param>
/// <param name="IncludeAlpha">Whether to keep alpha.</param>
/// <param name="BitDepth">The bits per channel.</param>
/// <param name="Dpi">The output resolution, or <see langword="null"/> to keep the document's.</param>
/// <param name="PdfFilter">The PDF filter.</param>
/// <param name="Encryption">PDF encryption, or <see langword="null"/>.</param>
/// <param name="PageIndices">The pages/frames to export, or <see langword="null"/> for all.</param>
public sealed record ExportJobSpec(
    PreviewDocument Document,
    string FormatId,
    string OutputPath,
    double Quality = 0.85,
    bool IncludeAlpha = true,
    int BitDepth = 8,
    double? Dpi = null,
    PdfExportFilter PdfFilter = PdfExportFilter.None,
    PdfEncryptionOptions? Encryption = null,
    IReadOnlyList<int>? PageIndices = null)
{
    /// <summary>
    /// Gets a value indicating whether a PDF export embeds the recognised (OCR) text of scanned pages as invisible text
    /// (M3 Export › "Embed recognised text"; the exporter resolves the layers through <c>ITextLayerProvider</c>).
    /// </summary>
    public bool EmbedRecognizedText { get; init; }
}

/// <summary>A batch export (multi-selected sidebar items → one folder, unified settings).</summary>
/// <param name="Documents">The documents.</param>
/// <param name="FormatId">The target format identifier.</param>
/// <param name="OutputFolder">The output folder.</param>
/// <param name="Template">The settings applied to every document (its document and output path are ignored).</param>
/// <param name="Conflict">The file-name conflict policy.</param>
public sealed record BatchExportSpec(
    IReadOnlyList<PreviewDocument> Documents,
    string FormatId,
    string OutputFolder,
    ExportJobSpec Template,
    FileNameConflictPolicy Conflict);

/// <summary>The status of one export.</summary>
public enum ExportStatus
{
    /// <summary>The file was written.</summary>
    Succeeded,

    /// <summary>The document was skipped (conflict policy, not applicable).</summary>
    Skipped,

    /// <summary>The requested option is not supported (e.g. a PDF filter before Milestone 2, QPDF absent).</summary>
    NotSupported,

    /// <summary>The export failed.</summary>
    Failed,

    /// <summary>The export was cancelled.</summary>
    Cancelled,
}

/// <summary>The result of one export.</summary>
/// <param name="Status">The status.</param>
/// <param name="OutputPath">The written (or intended) file.</param>
/// <param name="BytesWritten">The size of the written file.</param>
/// <param name="Message">A user-facing message (reason for skip/failure/not supported).</param>
/// <param name="Error">The failure, if any.</param>
public sealed record ExportResult(ExportStatus Status, string? OutputPath, long BytesWritten, string? Message = null, Exception? Error = null)
{
    /// <summary>Gets a value indicating whether the file was written.</summary>
    public bool Succeeded => Status == ExportStatus.Succeeded;

    /// <summary>
    /// Gets the report of the permanent redaction applied to the exported copy when the source PDF had staged redactions
    /// (M2-DESIGN §4 "Export scrubs too"), or <see langword="null"/> when nothing was staged or the export did not succeed.
    /// The open document itself is never redacted by an export.
    /// </summary>
    public RedactionReport? RedactionReport { get; init; }

    /// <summary>
    /// Gets a value indicating whether the redaction applied to the exported copy reported warnings or could not be
    /// verified (worth telling the user).
    /// </summary>
    public bool HasRedactionWarnings => RedactionReport is { } report && (report.HasWarnings || !report.Verified);

    /// <summary>Creates a success result.</summary>
    /// <param name="outputPath">The written file.</param>
    /// <param name="bytesWritten">Its size.</param>
    /// <returns>The result.</returns>
    public static ExportResult Success(string outputPath, long bytesWritten) => new(ExportStatus.Succeeded, outputPath, bytesWritten);

    /// <summary>Creates a not-supported result.</summary>
    /// <param name="outputPath">The intended file.</param>
    /// <param name="message">The actionable reason.</param>
    /// <returns>The result.</returns>
    public static ExportResult NotSupported(string? outputPath, string message) => new(ExportStatus.NotSupported, outputPath, 0, message);

    /// <summary>Creates a skipped result.</summary>
    /// <param name="outputPath">The intended file.</param>
    /// <param name="message">The reason.</param>
    /// <returns>The result.</returns>
    public static ExportResult Skipped(string? outputPath, string message) => new(ExportStatus.Skipped, outputPath, 0, message);

    /// <summary>Creates a failure result.</summary>
    /// <param name="outputPath">The intended file.</param>
    /// <param name="error">The failure.</param>
    /// <returns>The result.</returns>
    public static ExportResult Failure(string? outputPath, Exception error)
        => new(ExportStatus.Failed, outputPath, 0, (error ?? throw new ArgumentNullException(nameof(error))).Message, error);
}

/// <summary>The result of a batch export.</summary>
/// <param name="Items">One result per document, in input order.</param>
public sealed record BatchExportResult(IReadOnlyList<ExportResult> Items)
{
    /// <summary>Gets the number of written files.</summary>
    public int SucceededCount => Items.Count(i => i.Status == ExportStatus.Succeeded);

    /// <summary>Gets the number of documents that did not produce a file.</summary>
    public int FailedCount => Items.Count(i => i.Status is ExportStatus.Failed or ExportStatus.NotSupported);

    /// <summary>Gets the total bytes written.</summary>
    public long TotalBytes => Items.Sum(i => i.BytesWritten);
}

/// <summary>The export bus (images and PDFs; talks to the engines only through Core ports).</summary>
public interface IExportService
{
    /// <summary>Returns the formats a document kind can be exported to.</summary>
    /// <param name="source">The source document kind.</param>
    /// <param name="includeExtended">Whether to include Extended-tier formats (Alt held).</param>
    /// <returns>The formats in display order.</returns>
    IReadOnlyList<ExportFormatInfo> GetFormats(DocumentKind source, bool includeExtended);

    /// <summary>Estimates the output size by encoding to a counting stream.</summary>
    /// <param name="spec">The job.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The estimated size in bytes.</returns>
    Task<long> EstimateSizeAsync(ExportJobSpec spec, CancellationToken ct);

    /// <summary>Exports one document.</summary>
    /// <param name="spec">The job.</param>
    /// <param name="progress">Receives progress in [0, 1].</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The result (failures are reported, not thrown).</returns>
    Task<ExportResult> ExportAsync(ExportJobSpec spec, IProgress<double>? progress, CancellationToken ct);

    /// <summary>Exports several documents to a folder.</summary>
    /// <param name="spec">The batch.</param>
    /// <param name="progress">Receives progress in [0, 1].</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The per-document results.</returns>
    Task<BatchExportResult> ExportBatchAsync(BatchExportSpec spec, IProgress<double>? progress, CancellationToken ct);

    /// <summary>
    /// Reports how exporting <paramref name="document"/> to <paramref name="formatId"/> keeps its HDR content (M2; shown next
    /// to the format in the Export sheet). The default implementation reports <see cref="ExportHdrSupport.NotApplicable"/>.
    /// </summary>
    /// <param name="document">The source document.</param>
    /// <param name="formatId">The <see cref="WellKnownFormatIds"/> identifier of the target format.</param>
    /// <param name="bitDepth">The target bit depth when the format offers a choice (<see langword="null"/> = the format default).</param>
    /// <returns>The HDR support of the target.</returns>
    ExportHdrSupport GetHdrSupport(PreviewDocument document, string formatId, int? bitDepth = null) => ExportHdrSupport.NotApplicable;
}
