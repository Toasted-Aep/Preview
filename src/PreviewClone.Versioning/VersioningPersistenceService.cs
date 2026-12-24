using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.Documents;
using PreviewClone.Versioning.Internal;

namespace PreviewClone.Versioning;

/// <summary>
/// Decorates the app's <see cref="IDocumentPersistenceService"/> (registered by <c>AddPreviewCloneVersioning()</c>, so the Export
/// layer needs no change): every Save / Save As first calls <see cref="IVersionTracker.OnBeforeSaveAsync"/> for the file
/// about to be overwritten, then the inner save, then <see cref="IVersionTracker.OnAfterSaveAsync"/> for the written file.
/// Saves of one document are serialised with Auto-Save flushes and restores. Revert passes straight through.
/// <para>
/// Permanent redaction (M3-DESIGN §8 "Redaction and history"): a save of a PDF with staged redactions takes <b>no</b>
/// pre-save snapshot (it would keep the unredacted file), and after the redacted file is written every earlier version of
/// its chain is deleted (<see cref="IVersionTracker.PurgeHistoryAsync"/>) before the redacted state is stored as Last
/// Saved, so neither Revert To nor the Version History browser can bring the removed content back.
/// </para>
/// The awaits keep the caller's synchronization context, because the inner service updates the document model and must
/// run on the UI thread; the tracker itself works on the thread pool.
/// </summary>
public sealed class VersioningPersistenceService : IDocumentPersistenceService
{
    private readonly IVersionTracker _tracker;
    private readonly ILogger _logger;

    /// <summary>Initializes a new instance of the <see cref="VersioningPersistenceService"/> class.</summary>
    /// <param name="inner">The persistence service that writes files.</param>
    /// <param name="tracker">The version tracker.</param>
    /// <param name="logger">The logger (purge failures).</param>
    public VersioningPersistenceService(IDocumentPersistenceService inner, IVersionTracker tracker, ILogger<VersioningPersistenceService>? logger = null)
    {
        Inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _tracker = tracker ?? throw new ArgumentNullException(nameof(tracker));
        _logger = (ILogger?)logger ?? NullLogger.Instance;
    }

    /// <summary>Gets the decorated service.</summary>
    public IDocumentPersistenceService Inner { get; }

    /// <summary>
    /// Returns whether saving <paramref name="document"/> applies redactions permanently: a PDF with staged redaction marks
    /// (the same test as the Export layer's persistence service).
    /// </summary>
    /// <param name="document">The document.</param>
    /// <returns><see langword="true"/> when the next save redacts.</returns>
    public static bool HasStagedRedactions(PreviewDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return document.Payload is PdfDocState pdf
            && (pdf.StagedRedactions.Count > 0 || document.Overlay.ToAnnotationRecords().Any(r => r.Kind == AnnotationKind.Redact));
    }

    /// <inheritdoc />
    public async Task SaveAsync(PreviewDocument document, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(document);
        using (await DocumentSaveGate.EnterAsync(document, ct).ConfigureAwait(true))
        {
            var redacting = HasStagedRedactions(document);
            var target = document.FilePath;
            if (!string.IsNullOrEmpty(target) && !redacting)
            {
                await _tracker.OnBeforeSaveAsync(document, target, VersionReasons.BeforeSave, ct).ConfigureAwait(true);
            }

            await Inner.SaveAsync(document, ct).ConfigureAwait(true);
            var written = document.FilePath ?? target;
            if (!string.IsNullOrEmpty(written))
            {
                await AfterSaveAsync(document, written, redacting).ConfigureAwait(true);
            }
        }
    }

    /// <inheritdoc />
    public async Task SaveAsAsync(PreviewDocument document, string path, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using (await DocumentSaveGate.EnterAsync(document, ct).ConfigureAwait(true))
        {
            var redacting = HasStagedRedactions(document);
            if (!redacting)
            {
                await _tracker.OnBeforeSaveAsync(document, path, VersionReasons.BeforeSave, ct).ConfigureAwait(true);
            }

            await Inner.SaveAsAsync(document, path, ct).ConfigureAwait(true);
            await AfterSaveAsync(document, path, redacting).ConfigureAwait(true);
        }
    }

    /// <inheritdoc />
    public Task RevertAsync(PreviewDocument document, CancellationToken ct) => Inner.RevertAsync(document, ct);

    /// <inheritdoc />
    public Task<DocumentSaveResult> SaveDocumentAsync(PreviewDocument document, CancellationToken ct)
        => SaveDocumentAsync(document, VersionReasons.BeforeSave, ct);

    /// <summary>Saves like <see cref="SaveDocumentAsync(PreviewDocument, CancellationToken)"/> with an explicit pre-save snapshot reason.</summary>
    /// <param name="document">The document.</param>
    /// <param name="reason">The pre-save reason (<see cref="VersionReasons.BeforeSave"/> or <see cref="VersionReasons.AutoSave"/>).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The inner service's outcome.</returns>
    public async Task<DocumentSaveResult> SaveDocumentAsync(PreviewDocument document, string reason, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(document);
        using (await DocumentSaveGate.EnterAsync(document, ct).ConfigureAwait(true))
        {
            return await SaveDocumentCoreAsync(document, reason, ct).ConfigureAwait(true);
        }
    }

    /// <inheritdoc />
    public async Task<DocumentSaveResult> SaveDocumentAsAsync(PreviewDocument document, string path, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using (await DocumentSaveGate.EnterAsync(document, ct).ConfigureAwait(true))
        {
            var redacting = HasStagedRedactions(document);
            if (!redacting)
            {
                await _tracker.OnBeforeSaveAsync(document, path, VersionReasons.BeforeSave, ct).ConfigureAwait(true);
            }

            var result = await Inner.SaveDocumentAsAsync(document, path, ct).ConfigureAwait(true);
            if (result.Written && !string.IsNullOrEmpty(result.Path))
            {
                await AfterSaveAsync(document, result.Path, redacting || result.RedactionsApplied).ConfigureAwait(true);
            }

            return result;
        }
    }

    /// <summary>The save sequence without taking the document's save gate (the caller holds it).</summary>
    internal async Task<DocumentSaveResult> SaveDocumentCoreAsync(PreviewDocument document, string reason, CancellationToken ct)
    {
        var redacting = HasStagedRedactions(document);
        var target = document.FilePath;
        if (!string.IsNullOrEmpty(target) && !redacting)
        {
            await _tracker.OnBeforeSaveAsync(document, target, reason, ct).ConfigureAwait(true);
        }

        var result = await Inner.SaveDocumentAsync(document, ct).ConfigureAwait(true);
        if (result.Written && !string.IsNullOrEmpty(result.Path))
        {
            await AfterSaveAsync(document, result.Path, redacting || result.RedactionsApplied).ConfigureAwait(true);
        }

        return result;
    }

    private async Task AfterSaveAsync(PreviewDocument document, string path, bool purge)
    {
        if (purge)
        {
            await PurgeAsync(document, path).ConfigureAwait(true);
        }

        await _tracker.OnAfterSaveAsync(document, path, CancellationToken.None).ConfigureAwait(true);
    }

    private async Task PurgeAsync(PreviewDocument document, string path)
    {
        // The file is already redacted on disk; the purge must not be skipped because the caller gave up waiting.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await _tracker.PurgeHistoryAsync(document, path, CancellationToken.None).ConfigureAwait(true);
                return;
            }
            catch (Exception ex) when (attempt < 3)
            {
                _logger.LogWarning(ex, "Removing the earlier versions of {Path} after redaction failed (attempt {Attempt}); retrying.", path, attempt);
                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), CancellationToken.None).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Earlier versions of {Path} could not be removed after redaction; they remain in Version History.", path);
                return;
            }
        }
    }
}