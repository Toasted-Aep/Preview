using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Versioning;

namespace PreviewClone.Core.Session;

/// <summary>How a save that the user asked for ended.</summary>
public enum DocumentSaveOutcome
{
    /// <summary>The document is in its file.</summary>
    Saved,

    /// <summary>The user cancelled a question or the file picker; nothing was written.</summary>
    Cancelled,

    /// <summary>The save failed and the user was told why; the document keeps its changes.</summary>
    Failed,

    /// <summary>The document was closed while the save waited; nothing was written.</summary>
    DocumentClosed,
}

/// <summary>The result of <see cref="IDocumentSaveHost.WriteAsync"/>.</summary>
/// <param name="NeedsPngReason">
/// Not <see langword="null"/> when nothing was written because the picture has transparency that the format cannot store: why it
/// has to become a PNG.
/// </param>
/// <param name="Report">Shows what the user has to know about the written file, or <see langword="null"/>.</param>
public sealed record DocumentWriteResult(string? NeedsPngReason = null, Func<Task>? Report = null);

/// <summary>What <see cref="DocumentSaveFlow"/> needs from the window. Every member gets the document it is about.</summary>
public interface IDocumentSaveHost
{
    /// <summary>
    /// Commits typed text that is not a document command yet (an open form field), when the document is the one on screen.
    /// </summary>
    /// <param name="document">The document.</param>
    /// <returns>A task.</returns>
    Task CommitPendingEditsAsync(PreviewDocument document);

    /// <summary>Saves a 3D scene, which has its own rules.</summary>
    /// <param name="document">The scene's document.</param>
    /// <param name="saveAs">Whether to ask for a new file.</param>
    /// <returns>The outcome.</returns>
    Task<DocumentSaveOutcome> SaveSceneAsync(PreviewDocument document, bool saveAs);

    /// <summary>In Auto-Save mode, saves now and keeps the result as a version.</summary>
    /// <param name="document">The document.</param>
    /// <returns>The outcome, or <see langword="null"/> when the ordinary save has to run.</returns>
    Task<DocumentSaveOutcome?> TrySaveVersionAsync(PreviewDocument document);

    /// <summary>Counts the staged redactions a save would apply permanently.</summary>
    /// <param name="document">The document.</param>
    /// <returns>The count.</returns>
    int CountStagedRedactions(PreviewDocument document);

    /// <summary>Asks before staged redactions are applied permanently.</summary>
    /// <param name="document">The document.</param>
    /// <param name="count">Their number.</param>
    /// <returns><see langword="true"/> to apply them.</returns>
    Task<bool> ConfirmRedactionsAsync(PreviewDocument document, int count);

    /// <summary>Asks where to save the document.</summary>
    /// <param name="document">The document.</param>
    /// <param name="asPng">Whether it is saved as PNG, whatever its format is now.</param>
    /// <returns>The path, or <see langword="null"/> when the user cancels.</returns>
    Task<string?> PickSavePathAsync(PreviewDocument document, bool asPng);

    /// <summary>Asks whether to save a picture as PNG, because its format cannot store transparency.</summary>
    /// <param name="document">The document.</param>
    /// <param name="reason">Why the format cannot be used.</param>
    /// <returns><see langword="true"/> to save it as PNG.</returns>
    Task<bool> ConfirmPngAsync(PreviewDocument document, string reason);

    /// <summary>Writes the document. A failure is thrown; no question is asked and no message shown.</summary>
    /// <param name="document">The document.</param>
    /// <param name="path">The new file, or <see langword="null"/> for the document's own.</param>
    /// <returns>The result.</returns>
    Task<DocumentWriteResult> WriteAsync(PreviewDocument document, string? path);

    /// <summary>Tells the user that a save failed.</summary>
    /// <param name="document">The document.</param>
    /// <param name="error">The reason.</param>
    /// <returns>A task.</returns>
    Task ReportSaveFailureAsync(PreviewDocument document, Exception error);
}

/// <summary>
/// The decisions of Save and Save As, without any window code. A save belongs to the document it was asked for, whatever is on
/// screen by the time it runs: it is told the document, never looks for the active one, and checks after each wait that the
/// document is still open. Saves of one document run one after the other. Call from one thread (the UI thread).
/// </summary>
public sealed class DocumentSaveFlow
{
    private readonly WindowSession _session;
    private readonly DocumentWorkTracker _work;
    private readonly IDocumentSaveHost _host;
    private readonly Dictionary<PreviewDocument, Task<DocumentSaveOutcome>> _queued = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<PreviewDocument, Task<DocumentSaveOutcome>> _saveAs = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<PreviewDocument> _writing = new(ReferenceEqualityComparer.Instance);

    /// <summary>Initializes a new instance of the <see cref="DocumentSaveFlow"/> class.</summary>
    /// <param name="session">The window's documents.</param>
    /// <param name="work">The work that runs on them.</param>
    /// <param name="host">The window.</param>
    public DocumentSaveFlow(WindowSession session, DocumentWorkTracker work, IDocumentSaveHost host)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _work = work ?? throw new ArgumentNullException(nameof(work));
        _host = host ?? throw new ArgumentNullException(nameof(host));
    }

    /// <summary>
    /// Returns whether a save has to ask for a file: Save As, a document without one, or one whose file must not be replaced
    /// (<see cref="ProtectedFilePolicy"/>).
    /// </summary>
    /// <param name="document">The document.</param>
    /// <param name="saveAs">Whether the user chose Save As.</param>
    /// <returns>Whether to show the file picker.</returns>
    public static bool NeedsNewFile(PreviewDocument document, bool saveAs)
    {
        ArgumentNullException.ThrowIfNull(document);
        return saveAs || document.FilePath is null || ProtectedFilePolicy.SaveRequiresSaveAs(document);
    }

    /// <summary>Returns whether the document's file is being written now (and not a question or the file picker open).</summary>
    /// <param name="document">The document.</param>
    /// <returns><see langword="true"/> during the write.</returns>
    public bool IsWriting(PreviewDocument document) => _writing.Contains(document);

    /// <summary>
    /// Saves <paramref name="document"/>. While a save of it runs, one more waits for its turn and further requests join that one;
    /// a second Save As joins the one whose picker is open.
    /// </summary>
    /// <param name="document">The document to save, which need not be the active one.</param>
    /// <param name="saveAs">Whether to ask for a new file.</param>
    /// <returns>The outcome. Failures are reported to the user, not thrown.</returns>
    public Task<DocumentSaveOutcome> SaveAsync(PreviewDocument document, bool saveAs)
    {
        ArgumentNullException.ThrowIfNull(document);
        if ((saveAs ? _saveAs : _queued).TryGetValue(document, out var same))
        {
            return same;
        }

        if (saveAs)
        {
            var picking = SaveAsAsync(document);
            if (!picking.IsCompleted)
            {
                _saveAs.Add(document, picking);
            }

            return picking;
        }

        var started = false;
        var save = _work.RunExclusiveAsync(document, () =>
        {
            started = true;
            _queued.Remove(document);
            return SaveSafelyAsync(document, saveAs: false);
        });
        if (!started)
        {
            _queued.Add(document, save);
        }

        return save;
    }

    private async Task<DocumentSaveOutcome> SaveAsAsync(PreviewDocument document)
    {
        try
        {
            return await _work.RunExclusiveAsync(document, () => SaveSafelyAsync(document, saveAs: true)).ConfigureAwait(true);
        }
        finally
        {
            _saveAs.Remove(document);
        }
    }

    private async Task<DocumentWriteResult> WriteAsync(PreviewDocument document, string? path)
    {
        _writing.Add(document);
        try
        {
            return await _host.WriteAsync(document, path).ConfigureAwait(true);
        }
        finally
        {
            _writing.Remove(document);
        }
    }

    private async Task<DocumentSaveOutcome> SaveSafelyAsync(PreviewDocument document, bool saveAs)
    {
        try
        {
            return await SaveCoreAsync(document, saveAs).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await _host.ReportSaveFailureAsync(document, ex).ConfigureAwait(true);
            return DocumentSaveOutcome.Failed;
        }
    }

    private async Task<DocumentSaveOutcome> SaveCoreAsync(PreviewDocument document, bool saveAs)
    {
        if (!_session.IsOpen(document))
        {
            return DocumentSaveOutcome.DocumentClosed;
        }

        // An edit that has not finished yet (turning a very large picture) was asked for before the save and belongs to it.
        await _host.CommitPendingEditsAsync(document).ConfigureAwait(true);
        await document.UndoStack.WhenIdleAsync().ConfigureAwait(true);
        if (!_session.IsOpen(document))
        {
            return DocumentSaveOutcome.DocumentClosed;
        }

        if (document.Kind == DocumentKind.Scene3D)
        {
            return await _host.SaveSceneAsync(document, saveAs).ConfigureAwait(true);
        }

        if (!saveAs)
        {
            if (await _host.TrySaveVersionAsync(document).ConfigureAwait(true) is { } version)
            {
                return version;
            }

            if (!_session.IsOpen(document))
            {
                return DocumentSaveOutcome.DocumentClosed;
            }
        }

        var confirmed = 0;
        if (await ConfirmRedactionsAsync().ConfigureAwait(true) is { } stopped)
        {
            return stopped;
        }

        string? path = null;
        if (NeedsNewFile(document, saveAs))
        {
            path = await _host.PickSavePathAsync(document, asPng: false).ConfigureAwait(true);
            if (path is null)
            {
                return DocumentSaveOutcome.Cancelled;
            }

            if (!_session.IsOpen(document))
            {
                return DocumentSaveOutcome.DocumentClosed;
            }

            if (await ConfirmRedactionsAsync().ConfigureAwait(true) is { } stoppedAfterPicker)
            {
                return stoppedAfterPicker;
            }
        }

        var result = await WriteAsync(document, path).ConfigureAwait(true);
        if (result.NeedsPngReason is { } reason)
        {
            // A picture that was already converted (Delete Selection accepted it) goes straight to the PNG save.
            var isPng = document.Payload is ImageDocState { SourceFormatId: WellKnownFormatIds.Png };
            if (!isPng && !await _host.ConfirmPngAsync(document, reason).ConfigureAwait(true))
            {
                return DocumentSaveOutcome.Cancelled;
            }

            path = _session.IsOpen(document) ? await _host.PickSavePathAsync(document, asPng: true).ConfigureAwait(true) : null;
            if (path is null || !_session.IsOpen(document))
            {
                return _session.IsOpen(document) ? DocumentSaveOutcome.Cancelled : DocumentSaveOutcome.DocumentClosed;
            }

            result = await WriteAsync(document, path).ConfigureAwait(true);
            if (result.NeedsPngReason is { } still)
            {
                throw new InvalidOperationException(still); // The user picked another format in the picker.
            }
        }

        if (result.Report is { } report)
        {
            await report().ConfigureAwait(true);
        }

        return DocumentSaveOutcome.Saved;

        // Redactions cannot be undone once written, so each one has to be confirmed: also those staged while a question was open.
        async Task<DocumentSaveOutcome?> ConfirmRedactionsAsync()
        {
            while (_host.CountStagedRedactions(document) is var count && count > confirmed)
            {
                if (!await _host.ConfirmRedactionsAsync(document, count).ConfigureAwait(true))
                {
                    return DocumentSaveOutcome.Cancelled;
                }

                if (!_session.IsOpen(document))
                {
                    return DocumentSaveOutcome.DocumentClosed;
                }

                confirmed = count;
            }

            return null;
        }
    }
}
