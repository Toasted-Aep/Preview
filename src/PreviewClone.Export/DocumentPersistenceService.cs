using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Export;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Metadata;
using PreviewClone.Core.Abstractions.Overlay;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Versioning;
using PreviewClone.Export.Internal;
using PreviewClone.Export.IO;

namespace PreviewClone.Export;

/// <summary>
/// Save / Save As / Revert (SPEC §8 explicit save) through Core ports only. PDFs get the overlay's annotations written
/// into the engine handle and are saved by the structure editor; images are re-encoded in their format by the codec
/// registry. Every write goes to a temporary sibling first and atomically replaces the target. Transparency is never
/// dropped silently: saving transparent pixels into an opaque format throws <see cref="AlphaGuardrailException"/>.
/// <para><b>M2.</b> A PDF with staged redactions (overlay redaction items and/or <see cref="PdfDocState.StagedRedactions"/>)
/// is saved as: overlay annotations written without the staged boxes → <see cref="IPdfRedactionService.RedactToFileAsync"/>
/// (a private copy is redacted and written as a sanitized full rewrite; the open document is untouched, so a failed write
/// changes nothing) → the document is reloaded from disk with the password that opened it and its undo history cleared, because a written redaction cannot be undone (<see cref="DocumentSaveResult"/>). Image saves bake
/// <see cref="ImageDocState.Adjustments"/> through <see cref="IImageAdjustmentProcessor"/> and keep HDR content as
/// <see cref="HdrExportPolicy"/> describes (Ultra HDR JPEGs carry their gain map).</para>
/// The document itself (save point, path, payload on Revert) is only changed after resuming on the caller's
/// synchronization context, because the model raises UI-bound change notifications: call from the UI thread.
/// </summary>
public sealed class DocumentPersistenceService : IDocumentPersistenceService
{
    /// <summary>The quality used when Save has to re-encode a lossy format.</summary>
    public const double SaveQuality = 0.92;

    private readonly IImageCodecRegistry? _codecs;
    private readonly IPdfEngine? _pdfEngine;
    private readonly IPdfStructureEditor? _pdfEditor;
    private readonly IReadOnlyList<IDocumentEngine> _engines;
    private readonly ILogger _logger;
    private readonly IPdfRedactionService? _redaction;
    private readonly ImageRenditionBuilder _renditions;
    private readonly IMetadataService? _metadata;
    private readonly IFileIdentityService? _identity;

    /// <summary>Initializes a new instance of the <see cref="DocumentPersistenceService"/> class. Every port is optional.</summary>
    /// <param name="codecs">The image codec registry (image save and revert fallback).</param>
    /// <param name="pdfEngine">The PDF engine (handles of open PDFs).</param>
    /// <param name="pdfEditor">The PDF structure editor (annotation write-back and save).</param>
    /// <param name="engines">The document engines (Revert re-opens the file with the engine of the document's kind).</param>
    /// <param name="logger">The logger.</param>
    /// <param name="rasterizer">The host's markup rasterizer: image markup is burned into the saved pixels.</param>
    /// <param name="redaction">The permanent redaction engine (required to save a PDF with staged redactions).</param>
    /// <param name="adjustments">The Adjust Color processor; the CPU reference implementation is used when none is registered.</param>
    /// <param name="metadata">The metadata writer: an image's alt text (M3 §5) is written into the saved file when it differs from what the file holds.</param>
    /// <param name="identity">Recognises a protected 16-bit original under another path (short name, junction, hard link); paths are compared when none is registered.</param>
    public DocumentPersistenceService(
        IImageCodecRegistry? codecs = null,
        IPdfEngine? pdfEngine = null,
        IPdfStructureEditor? pdfEditor = null,
        IEnumerable<IDocumentEngine>? engines = null,
        ILogger<DocumentPersistenceService>? logger = null,
        IOverlayRasterizer? rasterizer = null,
        IPdfRedactionService? redaction = null,
        IImageAdjustmentProcessor? adjustments = null,
        IMetadataService? metadata = null,
        IFileIdentityService? identity = null)
    {
        _codecs = codecs;
        _identity = identity;
        _metadata = metadata;
        _pdfEngine = pdfEngine;
        _pdfEditor = pdfEditor;
        _engines = engines?.ToArray() ?? [];
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _redaction = redaction;
        _renditions = new ImageRenditionBuilder(adjustments ?? new CpuImageAdjustmentProcessor(), rasterizer);
    }

    /// <summary>
    /// Gets or sets a value indicating whether a save that applied redactions reloads the document from the written file
    /// and clears its undo history itself (default), unless the document was changed in the meantime
    /// (<see cref="DocumentSaveResult.HasLaterChanges"/>). When <see langword="false"/>, <see cref="DocumentSaveResult.RequiresReload"/>
    /// tells the caller to do it (<see cref="RevertAsync"/>).
    /// </summary>
    public bool ReloadAfterRedaction { get; set; } = true;

    /// <inheritdoc/>
    /// <exception cref="InvalidOperationException">The document is read-only, was forked (needs Save As), or has no file yet.</exception>
    /// <exception cref="NotSupportedException">The document's format cannot be written, or redactions are staged but no redaction engine is installed.</exception>
    /// <exception cref="AlphaGuardrailException">The pixels are transparent but the format is opaque.</exception>
    public Task SaveAsync(PreviewDocument document, CancellationToken ct) => SaveDocumentAsync(document, ct);

    /// <inheritdoc/>
    /// <exception cref="InvalidOperationException">The document is read-only.</exception>
    /// <exception cref="NotSupportedException">The target format cannot be written, or redactions are staged but no redaction engine is installed.</exception>
    /// <exception cref="AlphaGuardrailException">The pixels are transparent but the target format is opaque.</exception>
    public Task SaveAsAsync(PreviewDocument document, string path, CancellationToken ct) => SaveDocumentAsAsync(document, path, ct);

    /// <summary>Saves the document to its file (see <see cref="SaveAsync"/>) and reports what the save did.</summary>
    /// <param name="document">The document.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The outcome: whether redactions were applied and the document reloaded, and how HDR content was kept.</returns>
    /// <exception cref="InvalidOperationException">
    /// The document is read-only, was forked (needs Save As), has no file yet, or its file holds more than the document, such as
    /// layers or 16 bits per channel (<see cref="ProtectedFilePolicy"/>, needs Save As).
    /// </exception>
    /// <exception cref="NotSupportedException">The document's format cannot be written, or redactions are staged but no redaction engine is installed.</exception>
    /// <exception cref="AlphaGuardrailException">The pixels are transparent but the format is opaque.</exception>
    /// <exception cref="ImageTooLargeException">There is not enough memory to write the picture; the file and the document are unchanged.</exception>
    public async Task<DocumentSaveResult> SaveDocumentAsync(PreviewDocument document, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(document);
        EnsureNotReadOnly(document);
        if (document.PersistenceMode == PersistenceMode.CopyOnEditForked && !ProtectedFilePolicy.ProtectsFile(document))
        {
            throw new InvalidOperationException($"\"{document.DisplayName}\" was opened as an unsaved copy. Use Save As to choose where to save it.");
        }

        var path = Path.GetFullPath(document.FilePath ?? throw new InvalidOperationException($"\"{document.DisplayName}\" has not been saved yet. Use Save As."));
        if (!document.IsDirty && File.Exists(path) && !HasStagedRedactions(document))
        {
            return new DocumentSaveResult(path, Written: false);
        }

        ProtectedOriginal.ThrowIfTarget(document, path, _identity);
        var outcome = await WriteAsync(document, path, ct).ConfigureAwait(true);
        return await FinishAsync(document, path, outcome, ct).ConfigureAwait(true);
    }

    /// <summary>Saves the document to a new file (see <see cref="SaveAsAsync"/>) and reports what the save did.</summary>
    /// <remarks>
    /// A clean document saved under another name in the same format is duplicated byte for byte (no re-encode) unless
    /// redactions are staged. On success the document refers to <paramref name="path"/>, and a forked document becomes an
    /// ordinary one. A picture whose file holds more than the document (<see cref="ProtectedFilePolicy"/>) is not written over
    /// that file: an unedited one is left as it is, an edited one is refused.
    /// </remarks>
    /// <param name="document">The document.</param>
    /// <param name="path">The new file.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The outcome.</returns>
    /// <exception cref="InvalidOperationException">The document is read-only, or the target is its own protected file (<see cref="ProtectedFilePolicy"/>).</exception>
    /// <exception cref="NotSupportedException">The target format cannot be written, or redactions are staged but no redaction engine is installed.</exception>
    /// <exception cref="AlphaGuardrailException">The pixels are transparent but the target format is opaque.</exception>
    /// <exception cref="ImageTooLargeException">There is not enough memory to write the picture; the files and the document are unchanged.</exception>
    public async Task<DocumentSaveResult> SaveDocumentAsAsync(PreviewDocument document, string path, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        EnsureNotReadOnly(document);
        var target = Path.GetFullPath(path);
        var original = document.FilePath is { } p ? Path.GetFullPath(p) : null;
        if (ProtectedOriginal.IsTarget(document, target, _identity))
        {
            // Without edits the file already is what the user asks for.
            return !document.IsDirty
                ? new DocumentSaveResult(original!, Written: false)
                : throw new InvalidOperationException(ProtectedFilePolicy.OverwriteRefusal(document));
        }

        var outcome = WriteOutcome.Plain;
        string? note = null;
        if (!document.IsDirty
            && !HasStagedRedactions(document)
            && original is not null
            && !string.Equals(original, target, StringComparison.OrdinalIgnoreCase)
            && File.Exists(original)
            && IsSameFormat(document, original, target))
        {
            var savePoint = document.UndoStack.GetCurrentSavePoint();
            await ExportFiles.WriteAtomicAsync(target, temp => CopyFileAsync(original, temp, ct), ct).ConfigureAwait(true);
            document.UndoStack.MarkSaved(savePoint);
        }
        else
        {
            var protectedNote = ProtectedFilePolicy.ProtectsFile(document) ? ProtectedFilePolicy.SavedCopyNote(document) : null;
            outcome = await WriteAsync(document, target, ct).ConfigureAwait(true);
            note = protectedNote ?? DepthNote(document, target);
        }

        document.FilePath = target;
        if (document.PersistenceMode == PersistenceMode.CopyOnEditForked)
        {
            document.PersistenceMode = PersistenceMode.ExplicitSave;
        }

        var result = await FinishAsync(document, target, outcome, ct).ConfigureAwait(true);
        return result with { Note = result.Note ?? note };
    }

    /// <summary>Returns the note for a 16-bit image that was just written to a format with 8 bits per channel.</summary>
    private string? DepthNote(PreviewDocument document, string path)
        => document.Payload is ImageDocState image
            && image.Frames.Any(f => f.Format.IsInteger16())
            && _codecs?.FindByExtension(Path.GetExtension(path)) is { } format
            && format.BitDepths.DefaultIfEmpty(8).Max() <= 8
                ? $"The image has 16 bits per channel. {format.DisplayName} files hold 8, so the finest tones were rounded."
                : null;

    /// <inheritdoc/>
    /// <remarks>
    /// Re-opens the file with the engine of the document's kind and moves its content (payload, engine handle, overlay,
    /// metadata, capabilities) into <paramref name="document"/>, then clears the undo history and marks it clean.
    /// Images fall back to decoding through the codec registry when no image engine is registered.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The document has no file, or an undo transaction is open.</exception>
    /// <exception cref="FileNotFoundException">The file no longer exists.</exception>
    /// <exception cref="PasswordRequiredException">The file needs a password to re-open.</exception>
    public async Task RevertAsync(PreviewDocument document, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(document);
        var path = document.FilePath ?? throw new InvalidOperationException($"\"{document.DisplayName}\" has never been saved, so there is nothing to revert to.");
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"\"{document.DisplayName}\" no longer exists on disk.", path);
        }

        if (document.UndoStack.IsInTransaction)
        {
            throw new InvalidOperationException("Finish the current edit before reverting.");
        }

        var engine = ResolveEngine(document);
        if (engine is not null)
        {
            await RevertFromEngineAsync(document, engine, path, keepLaterChanges: false, ct).ConfigureAwait(true);
        }
        else if (document.Payload is ImageDocState && _codecs is not null)
        {
            await RevertImageFromCodecsAsync(document, _codecs, path, ct).ConfigureAwait(true);
            document.UndoStack.Clear();
            document.UndoStack.MarkSaved();
        }
        else
        {
            throw new NotSupportedException($"Reverting {document.Kind} documents requires the {document.Kind} engine.");
        }

        if (document.PersistenceMode == PersistenceMode.CopyOnEditForked && document.Payload is ImageDocState)
        {
            // An image is only a copy while it has edits that must not go into its protected file.
            document.PersistenceMode = PersistenceMode.ExplicitSave;
        }

        _logger.LogInformation("Reverted {Document} to the saved file", document.DisplayName);
    }

    /// <summary>Returns whether a PDF document has staged redactions (overlay items or <see cref="PdfDocState.StagedRedactions"/>).</summary>
    /// <param name="document">The document.</param>
    /// <returns><see langword="true"/> when saving would apply redactions.</returns>
    public static bool HasStagedRedactions(PreviewDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return document.Payload is PdfDocState pdf
            && (pdf.StagedRedactions.Count > 0 || document.Overlay.ToAnnotationRecords().Any(r => r.Kind == Core.Abstractions.Annotations.AnnotationKind.Redact));
    }

    private static void EnsureNotReadOnly(PreviewDocument document)
    {
        if (document.PersistenceMode == PersistenceMode.ReadOnly)
        {
            throw new InvalidOperationException($"\"{document.DisplayName}\" is read-only and cannot be saved. Use Export to write a copy.");
        }
    }

    private static async Task CopyFileAsync(string source, string destination, CancellationToken ct)
    {
        var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using (input.ConfigureAwait(false))
        {
            var output = ExportFiles.CreateOutputStream(destination);
            await using (output.ConfigureAwait(false))
            {
                await input.CopyToAsync(output, ct).ConfigureAwait(false);
            }
        }
    }

    private static void ClampViewState(PreviewDocument document, int itemCount)
    {
        document.ViewState.SetSelectedPages([]);
        if (document.ViewState.ActiveIndex >= Math.Max(1, itemCount))
        {
            document.ViewState.ActiveIndex = Math.Max(0, itemCount - 1);
        }
    }

    private static int CountItems(MediaPayload payload) => payload switch
    {
        PdfDocState pdf => pdf.PageCount,
        ImageDocState image => image.Frames.Count,
        _ => 1,
    };

    /// <summary>Replaces the content of a document by its file and clears the undo history.</summary>
    /// <param name="document">The document.</param>
    /// <param name="engine">The engine that opens the file.</param>
    /// <param name="path">The file.</param>
    /// <param name="keepLaterChanges">Whether a document with changes that are not in the file is left as it is.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Whether the document was replaced.</returns>
    private static async Task<bool> RevertFromEngineAsync(PreviewDocument document, IDocumentEngine engine, string path, bool keepLaterChanges, CancellationToken ct)
    {
        // A saved file keeps the encryption of the open document, so it re-opens with the password that opened it.
        var password = (document.EngineHandle as IPdfDocumentHandle)?.OpenPassword;
        var fresh = await engine.OpenAsync(new FileDocumentSource(path), new DocumentOpenOptions(password, document.PersistenceMode), ct).ConfigureAwait(true);
        try
        {
            if (fresh.Kind != document.Kind)
            {
                throw new InvalidDataException($"\"{Path.GetFileName(path)}\" re-opened as a {fresh.Kind} document, not {document.Kind}.");
            }

            if (keepLaterChanges && await HasLaterChangesAsync(document, ct).ConfigureAwait(true))
            {
                return false;
            }

            // From here to the cleared history nothing is awaited: an edit comes either before all of it or after it.
            var oldHandle = document.EngineHandle;
            document.Payload = fresh.Payload;
            document.Metadata = fresh.Metadata;
            document.Capabilities = fresh.Capabilities;
            document.Overlay.Clear();
            document.Overlay.LoadFrom(fresh.Overlay.ToAnnotationRecords());
            document.EngineHandle = fresh.EngineHandle;
            fresh.EngineHandle = null;
            ClampViewState(document, CountItems(document.Payload));
            document.UndoStack.Clear();
            document.UndoStack.MarkSaved();
            if (oldHandle is not null && !ReferenceEquals(oldHandle, document.EngineHandle))
            {
                await oldHandle.DisposeAsync().ConfigureAwait(false);
            }

            return true;
        }
        finally
        {
            await fresh.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Returns whether a document differs from what was last written. An edit that still runs is waited for: it was made on the
    /// content the document has now.
    /// </summary>
    private static async Task<bool> HasLaterChangesAsync(PreviewDocument document, CancellationToken ct)
    {
        do
        {
            await document.UndoStack.WhenIdleAsync(ct).ConfigureAwait(true);
        }
        while (document.UndoStack.IsBusy);

        return document.UndoStack.IsDirty || document.UndoStack.IsInTransaction;
    }

    private static async Task RevertImageFromCodecsAsync(PreviewDocument document, IImageCodecRegistry codecs, string path, CancellationToken ct)
    {
        DecodedImage decoded;
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, FileOptions.Asynchronous);
        await using (stream.ConfigureAwait(true))
        {
            decoded = await codecs.DecodeAsync(stream, codecs.FindByExtension(Path.GetExtension(path))?.Id, ct).ConfigureAwait(true);
        }

        if (decoded.Frames.Count == 0)
        {
            throw new InvalidDataException($"\"{Path.GetFileName(path)}\" contains no image.");
        }

        var first = decoded.Frames[0];
        document.Payload = new ImageDocState(decoded.Frames)
        {
            SourceFormatId = decoded.Format.Id,
            SourceHasAlpha = decoded.HasAlpha,
            SourceProfile = decoded.Profile,
            IsHdrContent = decoded.IsHdr,
            PeakHeadroom = decoded.PeakHeadroom,
            GainMap = decoded.GainMap,
            LoopCount = Math.Max(0, decoded.LoopCount),
            IsDepthReduced = decoded.IsDepthReduced,
            FileOnlyContent = decoded.FileOnlyContent,
            DpiX = first.DpiX,
            DpiY = first.DpiY,
        };
        document.Overlay.Clear();
        ClampViewState(document, decoded.Frames.Count);
    }

    private bool IsSameFormat(PreviewDocument document, string original, string target)
    {
        var originalExtension = Path.GetExtension(original);
        var targetExtension = Path.GetExtension(target);
        if (string.Equals(originalExtension, targetExtension, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return document.Payload switch
        {
            PdfDocState => string.Equals(targetExtension, ".pdf", StringComparison.OrdinalIgnoreCase),
            ImageDocState image => _codecs?.FindByExtension(targetExtension) is { } format && string.Equals(format.Id, image.SourceFormatId, StringComparison.Ordinal),
            _ => false,
        };
    }

    private IDocumentEngine? ResolveEngine(PreviewDocument document)
        => document.Kind == DocumentKind.Pdf && _pdfEngine is not null
            ? _pdfEngine
            : _engines.FirstOrDefault(e => e.Kind == document.Kind);

    /// <summary>
    /// After a redaction save: reload from the written file and clear the undo history (or ask the caller to). A document that
    /// was changed while the file was written stays as it is, staged redactions included.
    /// </summary>
    private async Task<DocumentSaveResult> FinishAsync(PreviewDocument document, string path, WriteOutcome outcome, CancellationToken ct)
    {
        if (outcome.Redaction is null)
        {
            return new DocumentSaveResult(path, Written: true, Hdr: outcome.Hdr);
        }

        if (await HasLaterChangesAsync(document, ct).ConfigureAwait(true))
        {
            return Keep();
        }

        var engine = ResolveEngine(document);
        if (!ReloadAfterRedaction || engine is null)
        {
            _logger.LogInformation("Redactions written to {Path}; the caller must reload {Document}", path, document.DisplayName);
            return new DocumentSaveResult(path, Written: true, outcome.Redaction, Reloaded: false);
        }

        if (!await RevertFromEngineAsync(document, engine, path, keepLaterChanges: true, ct).ConfigureAwait(true))
        {
            return Keep();
        }

        _logger.LogInformation("Redactions written to {Path}; {Document} reloaded and its undo history cleared", path, document.DisplayName);
        return new DocumentSaveResult(path, Written: true, outcome.Redaction, Reloaded: true);

        DocumentSaveResult Keep()
        {
            _logger.LogInformation("Redactions written to {Path}; {Document} was changed in the meantime and is not reloaded", path, document.DisplayName);
            return new DocumentSaveResult(path, Written: true, outcome.Redaction)
            {
                HasLaterChanges = true,
                Note = "The document was changed while it was being saved. The redactions are in the file, but the later changes are not. Save again to add them.",
            };
        }
    }

    private async Task<WriteOutcome> WriteAsync(PreviewDocument document, string path, CancellationToken ct)
    {
        // Capture the save point first: edits that land while the write is in flight keep the document dirty.
        var savePoint = document.UndoStack.GetCurrentSavePoint();
        WriteOutcome outcome;
        switch (document.Payload)
        {
            case PdfDocState pdf:
                outcome = new WriteOutcome(await WritePdfAsync(document, pdf, path, ct).ConfigureAwait(true), ExportHdrSupport.NotApplicable);
                break;
            case ImageDocState image:
                try
                {
                    var (formatId, hasTransparency, hdr) = await WriteImageAsync(document, image, path, ct).ConfigureAwait(true);

                    // Observable properties change on the caller's (UI) context, never on the encoder's thread.
                    image.SourceFormatId = formatId;
                    image.SourceHasAlpha = hasTransparency;
                    image.IsDepthReduced = false;
                    image.FileOnlyContent = FileOnlyContent.None;
                    outcome = new WriteOutcome(null, hdr);
                }
                catch (OutOfMemoryException ex)
                {
                    // Only this save fails: the file is written to a temporary sibling first, and the document keeps its edits.
                    throw ImageTooLargeException.NotEnoughMemory(ex);
                }

                break;
            default:
                throw new NotSupportedException($"Saving {document.Kind} documents arrives in a later milestone.");
        }

        document.UndoStack.MarkSaved(savePoint);
        return outcome;
    }

    /// <returns>The redaction report when staged redactions were applied, otherwise <see langword="null"/>.</returns>
    private async Task<RedactionReport?> WritePdfAsync(PreviewDocument document, PdfDocState pdf, string path, CancellationToken ct)
    {
        if (!string.Equals(Path.GetExtension(path), ".pdf", StringComparison.OrdinalIgnoreCase))
        {
            throw new NotSupportedException($"\"{document.DisplayName}\" is a PDF and can only be saved as a .pdf file. Use Export to convert it.");
        }

        var editor = _pdfEditor ?? throw new NotSupportedException("Saving PDFs requires the PDF engine.");
        var engine = _pdfEngine ?? throw new NotSupportedException("Saving PDFs requires the PDF engine.");
        var handle = engine.GetHandle(document);

        // Read the document model before the first await (it belongs to the UI thread).
        var redactions = StagedRedactionCollector.Collect(document, pdf, _logger);
        if (redactions.Count == 0)
        {
            await PdfOverlayWriter.WriteAsync(document, editor, handle, ct).ConfigureAwait(false);
            await ExportFiles.WriteAtomicAsync(path, temp => editor.SaveAsync(handle, temp, PdfSaveOptions.Default, ct), ct).ConfigureAwait(false);
            return null;
        }

        var redactor = _redaction ?? throw new NotSupportedException(
            $"\"{document.DisplayName}\" has {redactions.Count} staged redaction(s), but the permanent redaction engine is not installed. Nothing was saved.");
        var options = RedactionOptions.Default with { PageOrder = pdf.PageOrder.Select(p => p.Id).ToArray() };
        using var guard = new PageOrderGuard(document, pdf);
        await PdfOverlayWriter.WriteAsync(document, editor, handle, includeStagedRedactions: false, ct).ConfigureAwait(false);

        // The scrubber redacts a private copy and writes it sanitized: the open document is never scrubbed, so a failed or
        // cancelled write leaves it (and its undo history and staged boxes) exactly as it was.
        var report = RedactionReport.Empty;
        await ExportFiles.WriteAtomicAsync(
            path,
            async temp =>
            {
                report = await redactor.RedactToFileAsync(handle, redactions, options, temp, ct).ConfigureAwait(false);
                await guard.ThrowIfChangedAsync(ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
        foreach (var warning in report.Warnings)
        {
            _logger.LogWarning("Redaction of {Document}: {Warning}", document.DisplayName, warning);
        }

        if (!report.Verified)
        {
            _logger.LogWarning("Redaction of {Document} could not be verified", document.DisplayName);
        }

        return report;
    }

    /// <returns>The written format id, whether the written pixels carry transparency (applied by the caller on its context) and how HDR was kept.</returns>
    private async Task<(string FormatId, bool HasTransparency, ExportHdrSupport Hdr)> WriteImageAsync(PreviewDocument document, ImageDocState image, string path, CancellationToken ct)
    {
        var codecs = _codecs ?? throw new NotSupportedException("Saving images requires the image engine.");
        var altText = document.Metadata.AltText;
        var extension = Path.GetExtension(path);
        var format = codecs.FindByExtension(extension)
            ?? (image.SourceFormatId is { } id && document.FilePath is { } current
                && string.Equals(Path.GetFullPath(current), path, StringComparison.OrdinalIgnoreCase)
                    ? codecs.Formats.FirstOrDefault(f => string.Equals(f.Id, id, StringComparison.Ordinal))
                    : null)
            ?? throw new NotSupportedException($"\"{extension}\" is not an image format Preview Clone can write.");
        if (!format.CanEncode)
        {
            throw new NotSupportedException($"{format.DisplayName} files can be opened but not saved on this PC. Use Export to choose another format.");
        }

        if (image.Frames.Count == 0)
        {
            throw new InvalidOperationException($"\"{document.DisplayName}\" has no pixels to save.");
        }

        if (image.Frames.Count > 1 && !ImagePixels.HoldsEveryFrame(format, image.Frames))
        {
            throw new NotSupportedException($"{format.DisplayName} cannot store the {image.Frames.Count} frames of \"{document.DisplayName}\". Save as TIFF or GIF, or use Export to write a single frame.");
        }

        // Metadata of the file being replaced (or of the original, for Save As) travels into the new file when the
        // container is the same (see ImageMetadataCarrier).
        var metadataSource = document.FilePath is { } original && File.Exists(original) && string.Equals(image.SourceFormatId, format.Id, StringComparison.Ordinal)
            ? original
            : null;
        var profile = image.SourceProfile;
        var rendition = await _renditions.BuildAsync(document, image, image.Frames.ToArray(), format, bitDepth: null, ct).ConfigureAwait(true);
        var frames = rendition.Frames;

        // Every frame keeps its own markup (burned in above), delay and, for pages scanned at different DPI, resolution.
        var (dpiX, dpiY) = ImageResolution.ForFrames(image, frames);
        var hasTransparency = ImagePixels.HasTransparency(frames);
        if (hasTransparency && !format.SupportsAlpha)
        {
            var decision = AlphaGuardrailDecision.RequiresConversionToPng(
                $"{format.DisplayName} images cannot store transparency. Convert \"{document.DisplayName}\" to PNG to keep it, or cancel.");
            throw new AlphaGuardrailException(decision, format.Id);
        }

        // An opaque 16-bit scan is written without an alpha channel, which would make the file a third larger.
        var includeAlpha = format.SupportsAlpha && (hasTransparency || image.SourceHasAlpha || !frames.Any(f => f.Format.IsInteger16()));
        var options = new ImageEncodeOptions(
            format.Id,
            SaveQuality,
            includeAlpha,
            ImagePixels.NativeBitDepth(frames, format),
            dpiX,
            dpiY,
            profile)
        {
            GainMap = rendition.GainMap,
            LoopCount = image.LoopCount,
            KeepFrameDepth = true,
        };
        var carryXmp = rendition.GainMap is null;
        await ExportFiles.WriteAtomicAsync(
            path,
            async temp =>
            {
                // Straight into the file: a large TIFF or PSD can be over the 2 GB that fit into one array.
                var stream = ExportFiles.CreateOutputStream(temp);
                await using (stream.ConfigureAwait(false))
                {
                    await codecs.EncodeAsync(frames, stream, options, ct).ConfigureAwait(false);
                    await stream.FlushAsync(ct).ConfigureAwait(false);
                }

                if (metadataSource is null)
                {
                    return;
                }

                if (ImageMetadataCarrier.Supports(format.Id) && (ExportFiles.SizeOf(temp) > Array.MaxLength || ExportFiles.SizeOf(metadataSource) > Array.MaxLength))
                {
                    throw new ImageTooLargeException($"\"{document.DisplayName}\" is over 2 GB, so its camera data and descriptions could not be kept. Use Save As to store it as TIFF.");
                }

                await ImageMetadataCarrier.CarryFileAsync(format.Id, metadataSource, temp, carryXmp, ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(true);
        await PersistAltTextAsync(document, path, altText, keepsGainMap: rendition.GainMap is not null, ct).ConfigureAwait(true);
        return (format.Id, hasTransparency, rendition.Hdr);
    }

    /// <summary>
    /// Writes the document's alt text (XMP <c>Iptc4xmpCore:AltTextAccessibility</c>, M3 §5) into the saved file when the
    /// file does not already hold it (a new container, or an edit in the Inspector). Formats the lossless metadata writer
    /// cannot rewrite keep their pixels and simply go without; a failure is logged and never fails the save.
    /// </summary>
    /// <remarks>
    /// Ultra HDR files are skipped: the metadata writer would rewrite the JPEG container that also carries the gain map.
    /// </remarks>
    private async Task PersistAltTextAsync(PreviewDocument document, string path, string? altText, bool keepsGainMap, CancellationToken ct)
    {
        if (_metadata is null)
        {
            return;
        }

        var wanted = string.IsNullOrWhiteSpace(altText) ? null : altText.Trim();
        try
        {
            var written = await _metadata.ReadAsync(path, ct).ConfigureAwait(true);
            var current = string.IsNullOrWhiteSpace(written.AltText) ? null : written.AltText.Trim();
            if (string.Equals(current, wanted, StringComparison.Ordinal))
            {
                return;
            }

            if (keepsGainMap)
            {
                _logger.LogInformation("The alt text of {Document} was not written: the saved file carries an HDR gain map", document.DisplayName);
                return;
            }

            await _metadata.WriteAltTextAsync(path, wanted, ct).ConfigureAwait(true);
        }
        catch (NotSupportedException ex)
        {
            _logger.LogInformation("The alt text of {Document} was not written: {Reason}", document.DisplayName, ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "The alt text of {Document} could not be written into {Path}", document.DisplayName, path);
        }
    }

    /// <summary>What a write did beyond producing the file.</summary>
    /// <param name="Redaction">The redaction report when staged redactions were applied.</param>
    /// <param name="Hdr">How an image write kept its HDR content.</param>
    private readonly record struct WriteOutcome(RedactionReport? Redaction, ExportHdrSupport Hdr)
    {
        public static WriteOutcome Plain => new(null, ExportHdrSupport.NotApplicable);
    }
}
