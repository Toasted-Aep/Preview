using Microsoft.Extensions.Logging;
using PreviewClone.App.Versions;
using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Session;
using PreviewClone.Core.Versioning;
using PreviewClone.Export;

namespace PreviewClone.App.ViewModels;

/// <summary>
/// Closing and saving. The decisions are in Core (<see cref="DocumentCloseFlow"/>, <see cref="DocumentSaveFlow"/>), where the
/// orders of events are tested; this part shows their questions, pickers and messages. Everything here gets the document it is
/// about: a save or a close never looks for the active document, which can be another one by the time a wait has ended.
/// </summary>
internal sealed partial class ShellViewModel
{
    private readonly DocumentWorkTracker _work = new();
    private readonly DocumentSaveFlow _saves;
    private readonly DocumentCloseFlow _closes;

    /// <summary>The documents whose changes the user gave up since the window began to close.</summary>
    private readonly HashSet<PreviewDocument> _discardedByClosing = [];
    private Action? _changesDiscarded;

    /// <summary>
    /// Gets or sets a callback that commits in-place edits which are not document commands yet (an open Form Filling editor),
    /// awaited before every save and before the close check so typed text is never lost. It covers the active document.
    /// </summary>
    public Func<Task>? CommitPendingEditsAsync { get; set; }

    /// <summary>Gets a value indicating whether a document of the window has edits that are not saved.</summary>
    public bool HasUnsavedChanges => Session.AllDocuments.Any(d => !d.IsDisposed && d.IsDirty);

    /// <summary>The window begins to close: from now on a "Don't Save" counts in <see cref="HasWorkToKeep"/>.</summary>
    /// <param name="changesDiscarded">Runs after each such answer.</param>
    public void BeginClosing(Action changesDiscarded) => _changesDiscarded = changesDiscarded;

    /// <summary>The window is closed, or stays open after all and its documents keep their changes.</summary>
    public void EndClosing()
    {
        _changesDiscarded = null;
        _discardedByClosing.Clear();
    }

    /// <summary>
    /// Returns whether a document has changes, or work that is still running, that the user has not given up while the window closes.
    /// </summary>
    /// <param name="document">The document.</param>
    /// <returns><see langword="false"/> when nothing is lost without it.</returns>
    public bool HasWorkToKeep(PreviewDocument document) => !_discardedByClosing.Contains(document) && (document.IsDirty || _work.IsBusy(document));

    /// <summary>
    /// Runs work that replaces or moves a document's file (restoring a version, renaming) after a save that still runs; saves and
    /// closing wait for it in turn.
    /// </summary>
    /// <typeparam name="T">The result of the work.</typeparam>
    /// <param name="doc">The document.</param>
    /// <param name="work">The work; not called when the document was closed meanwhile.</param>
    /// <param name="whenClosed">The result when the document was closed meanwhile.</param>
    /// <returns>The result.</returns>
    internal Task<T> RunOnFileAsync<T>(PreviewDocument doc, Func<Task<T>> work, T whenClosed)
        => _work.RunExclusiveAsync(doc, () => Session.IsOpen(doc) ? work() : Task.FromResult(whenClosed));

    /// <summary>
    /// Renames or moves a document's file. It waits for a save that still runs, which would otherwise write the old file again.
    /// </summary>
    /// <param name="doc">The document.</param>
    /// <param name="targetOf">Returns the new path for the path the file has when its turn comes.</param>
    /// <returns>Whether the file was moved; <see langword="false"/> when it is there already or the document was closed.</returns>
    internal Task<bool> MoveFileAsync(PreviewDocument doc, Func<string, string> targetOf)
        => RunOnFileAsync(
            doc,
            async () =>
            {
                if (doc.IsDirty && Versioning is { } versioning && VersioningShell.IsAutoSaveMode(doc))
                {
                    // An Auto-Save may be writing the file: this waits for it.
                    await versioning.FlushAsync(doc, AutoSaveTrigger.Idle).ConfigureAwait(true);
                }

                if (doc.FilePath is not { } path || targetOf(path) is not { } target || string.Equals(target, path, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                File.Move(path, target);
                doc.FilePath = target;
                return true;
            },
            whenClosed: false);

    /// <summary>Closes the tab with <paramref name="groupId"/>, asking to save edited documents first.</summary>
    /// <param name="groupId">The group id.</param>
    /// <returns><see langword="true"/> when closed.</returns>
    public Task<bool> CloseGroupAsync(Guid groupId) => _closes.CloseGroupAsync(groupId);

    /// <summary>Asks to save every edited document of the window; returns <see langword="false"/> when the user cancels.</summary>
    /// <returns>Whether the window may close.</returns>
    public async Task<bool> PrepareCloseAsync()
    {
        if (!await _closes.CloseWindowAsync().ConfigureAwait(true))
        {
            return false;
        }

        CancelOpening(); // A file that is still being opened has no window to appear in any more.
        foreach (var doc in Session.AllDocuments.ToArray())
        {
            _documents.RememberPage(doc);
        }

        return true;
    }

    /// <summary>Disposes every document of the window (after <see cref="PrepareCloseAsync"/>).</summary>
    /// <returns>A task.</returns>
    public async Task DisposeDocumentsAsync()
    {
        foreach (var doc in Session.AllDocuments.ToArray())
        {
            await DisposeDocumentAsync(doc).ConfigureAwait(true);
        }
    }

    private Task CloseActiveDocumentAsync() => _document is { } doc ? _closes.CloseDocumentAsync(doc) : Task.CompletedTask;

    private Task SaveActiveDocumentAsync(bool saveAs)
        => _document is { } doc && Host is not null ? _saves.SaveAsync(doc, saveAs) : Task.CompletedTask;

    private Task CommitPendingEditsOfAsync(PreviewDocument doc)
        => ReferenceEquals(doc, _document) && CommitPendingEditsAsync is { } commit ? commit() : Task.CompletedTask;

    private async Task DisposeDocumentAsync(PreviewDocument doc)
    {
        try
        {
            _documents.RememberPage(doc);
            UnregisterVersioning(doc);
            await doc.DisposeAsync().ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Disposing {Document} failed.", doc);
        }
    }

    /// <summary>The window's side of closing and saving.</summary>
    private sealed class CloseSaveHost(ShellViewModel shell) : IDocumentCloseHost, IDocumentSaveHost
    {
        public Task CommitPendingEditsAsync(PreviewDocument document) => shell.CommitPendingEditsOfAsync(document);

        public Task<bool> TryAutoSaveAsync(PreviewDocument document) => shell.TryAutoSaveOnCloseAsync(document);

        public async Task<DocumentCloseAnswer> AskAsync(PreviewDocument document, Func<bool> isStillNeeded)
        {
            if (shell.Host?.XamlRoot is not { } root)
            {
                return DocumentCloseAnswer.Discard; // The window has no content any more: nobody can answer.
            }

            shell._logger.LogDebug("Closing {Document}: asking about its changes.", document.DisplayName);
            var answer = await Views.Sheets.ConfirmCloseAsync(root, () =>
            {
                if (!isStillNeeded())
                {
                    return null;
                }

                shell.ActivateDocument(document); // The question is about what is on screen behind it.
                return (document.DisplayName, CountStagedRedactions(document));
            }).ConfigureAwait(true);
            if (answer == DocumentCloseAnswer.Discard && shell._changesDiscarded is { } discarded)
            {
                shell._discardedByClosing.Add(document);
                discarded();
            }

            return answer;
        }

        public Task ReportStillSavingAsync(PreviewDocument document)
            => shell.ShowMessageAsync(
                $"“{document.DisplayName}” is still being saved.",
                "Its folder is not answering, or the file is very large. The document stays open until the file is written.");

        public Task ReleaseAsync(PreviewDocument document) => shell.DisposeDocumentAsync(document);

        public Task<DocumentSaveOutcome> SaveSceneAsync(PreviewDocument document, bool saveAs) => shell.Save3DAsync(document, saveAs);

        public async Task<DocumentSaveOutcome?> TrySaveVersionAsync(PreviewDocument document)
        {
            // Auto-Save mode: Ctrl+S is "Save a Version" (Versions/ShellViewModel.Versioning.cs).
            var outcome = await shell.TrySaveVersionAsync(document).ConfigureAwait(true);
            if (outcome is not null)
            {
                shell.RefreshState();
            }

            return outcome;
        }

        /// <summary>Counts what Save applies permanently: only PDFs, image markup is burned into the pixels like any other.</summary>
        public int CountStagedRedactions(PreviewDocument document)
            => document.Kind == DocumentKind.Pdf ? ShellViewModel.CountStagedRedactions(document) : 0;

        public Task<bool> ConfirmRedactionsAsync(PreviewDocument document, int count)
            => shell.Host?.XamlRoot is { } root ? Views.Sheets.ConfirmStagedRedactionsAsync(root, count) : Task.FromResult(false);

        public Task<string?> PickSavePathAsync(PreviewDocument document, bool asPng)
        {
            if (shell.Host is not { } host)
            {
                return Task.FromResult<string?>(null);
            }

            var extension = asPng ? ".png"
                : document.FilePath is { } p ? Path.GetExtension(p)
                : document.Kind == DocumentKind.Pdf ? ".pdf" : ".png";
            var label = document.Kind == DocumentKind.Pdf ? "PDF document" : $"{extension.TrimStart('.').ToUpperInvariant()} image";
            return host.PickSavePathAsync(SuggestedSaveName(document), extension, label);
        }

        public Task<bool> ConfirmPngAsync(PreviewDocument document, string reason)
            => shell.Host is { } host ? host.ConfirmAlphaConversionAsync(reason) : Task.FromResult(false);

        public async Task<DocumentWriteResult> WriteAsync(PreviewDocument document, string? path)
        {
            var previousPayload = document.Payload;
            try
            {
                // The save itself marks the state it wrote as saved; marking the current state here would hide an edit made meanwhile.
                var result = path is null
                    ? await shell._documents.SaveAsync(document).ConfigureAwait(true)
                    : await shell._documents.SaveAsAsync(document, path).ConfigureAwait(true);
                return new DocumentWriteResult(Report: await shell.CompleteSaveAsync(document, result, previousPayload).ConfigureAwait(true));
            }
            catch (AlphaGuardrailException alpha)
            {
                // The edited pixels contain transparency that the source format cannot store: offer the PNG conversion.
                return new DocumentWriteResult(alpha.Decision.Reason ?? alpha.Message);
            }
            finally
            {
                shell.RefreshState();
            }
        }

        public Task ReportSaveFailureAsync(PreviewDocument document, Exception error)
            => shell.ReportFailureAsync($"“{document.DisplayName}” couldn’t be saved.", error);
    }
}
