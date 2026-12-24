using PreviewClone.Core.Abstractions.Export;
using PreviewClone.Core.Abstractions.Pdf;

namespace PreviewClone.Core.Abstractions.Persistence;

/// <summary>The outcome of <see cref="IDocumentPersistenceService.SaveDocumentAsync"/> / <see cref="IDocumentPersistenceService.SaveDocumentAsAsync"/>.</summary>
/// <param name="Path">The file that was written (or left as is when the document was clean).</param>
/// <param name="Written">Whether a file was written (<see langword="false"/> for a clean document saved in place).</param>
/// <param name="RedactionReport">
/// The report of the permanent redaction applied before a sanitized save, or <see langword="null"/> when no redaction was
/// staged (a plain save).
/// </param>
/// <param name="Reloaded">
/// Whether the service already reloaded the document from the written file and cleared its undo history (the Export
/// layer's persistence service does so by default after a redaction save).
/// </param>
/// <param name="Hdr">How an image save kept its HDR content (<see cref="ExportHdrSupport.NotApplicable"/> for PDFs and SDR images).</param>
public sealed record DocumentSaveResult(string Path, bool Written, RedactionReport? RedactionReport = null, bool Reloaded = false, ExportHdrSupport Hdr = ExportHdrSupport.NotApplicable)
{
    /// <summary>
    /// Gets what the user should know about a save that succeeded, for example that the chosen format holds fewer bits per
    /// channel than the picture, or <see langword="null"/>. The caller shows it.
    /// </summary>
    public string? Note { get; init; }

    /// <summary>Gets a value indicating whether staged redactions were applied permanently.</summary>
    public bool RedactionsApplied => RedactionReport is not null;

    /// <summary>
    /// Gets a value indicating whether the caller must reload the document from <see cref="Path"/> and clear its undo history
    /// (redaction cannot be undone once written): <see cref="IDocumentPersistenceService.RevertAsync"/> does exactly that.
    /// Never when the document <see cref="HasLaterChanges"/>, which a reload would lose.
    /// </summary>
    public bool RequiresReload => RedactionsApplied && !Reloaded && !HasLaterChanges;

    /// <summary>
    /// Gets a value indicating whether the document was changed while its redactions were written. The file is redacted, but it
    /// does not have those changes, so the document was not replaced by it: it keeps the changes, its staged redactions and its
    /// undo history, and has to be saved again.
    /// </summary>
    public bool HasLaterChanges { get; init; }

    /// <summary>Gets a value indicating whether the document's undo history was cleared by the save.</summary>
    public bool UndoHistoryCleared => RedactionsApplied && Reloaded;
}
