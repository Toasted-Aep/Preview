using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PreviewClone.App.Versions;
using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Session;

namespace PreviewClone.App.ViewModels;

/// <summary>
/// The shell's hooks into the local Version Store and Auto-Save (M3-DESIGN §8): documents are registered with the
/// <see cref="VersioningShell"/> on open and unregistered on close, Ctrl+S is "Save a Version" in Auto-Save mode, closing an
/// Auto-Save document saves it silently instead of asking, the subtitle shows "Edited"/"Saved", and File › Revert To and the
/// Version History browser restore versions through here.
/// </summary>
internal sealed partial class ShellViewModel
{
    private VersioningShell? _versioning;
    private bool _versioningResolved;

    /// <summary>Gets the shared versioning service, or <see langword="null"/> when it is not registered.</summary>
    internal VersioningShell? Versioning
    {
        get
        {
            if (!_versioningResolved)
            {
                _versioningResolved = true;
                try
                {
                    _versioning = Services.GetService<VersioningShell>();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    _logger.LogWarning(ex, "Local versioning is unavailable.");
                }

                if (_versioning is not null)
                {
                    _versioning.StatusChanged += OnVersioningStatusChanged;
                    _versioning.AutoSaveFailed += OnAutoSaveFailed;
                }
            }

            return _versioning;
        }
    }

    /// <summary>Gets a value indicating whether the active document is in Auto-Save mode (Ctrl+S is "Save a Version").</summary>
    public bool IsAutoSaveMode => VersioningShell.IsAutoSaveMode(_document) && Versioning is not null;

    /// <summary>Gets the File menu text of the Save command ("Save", or "Save a Version" in Auto-Save mode).</summary>
    public string SaveMenuText => IsAutoSaveMode && _document?.FilePath is not null ? "Save a Version" : "Save";

    /// <summary>Gets a value indicating whether File › Revert To can restore versions of the active document.</summary>
    public bool CanRevertToVersion => Versioning?.CanRestore(_document) == true;

    /// <summary>Gets a value indicating whether the Version History of the active document can be browsed.</summary>
    public bool CanBrowseVersions => Versioning?.CanBrowse(_document) == true;

    /// <summary>Gets the subtitle's save-state word ("Edited", "Saved") or <see langword="null"/>.</summary>
    private string? SaveStatusWord
    {
        get
        {
            if (_document is not { } doc)
            {
                return null;
            }

            if (doc is { Kind: DocumentKind.Image, PersistenceMode: PersistenceMode.CopyOnEditForked })
            {
                return Core.Versioning.ProtectedFilePolicy.ForkedSubtitle;
            }

            var status = Versioning?.GetStatus(doc) ?? (doc.IsDirty ? DocumentSaveStatus.Edited : DocumentSaveStatus.None);
            return status switch
            {
                DocumentSaveStatus.Edited => "Edited",
                DocumentSaveStatus.Saved => "Saved",
                _ => null,
            };
        }
    }

    /// <summary>
    /// Opens the browser's "Restore": replaces the document's file with <paramref name="version"/> and reloads it. Unsaved
    /// changes of an Auto-Save document are saved first (they become a version); otherwise the user confirms discarding them.
    /// </summary>
    /// <param name="doc">The live document.</param>
    /// <param name="version">The version to restore.</param>
    /// <returns><see langword="true"/> when the version was restored.</returns>
    internal Task<bool> RestoreVersionAsync(PreviewDocument doc, VersionInfo version)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(version);
        return RunOnFileAsync(doc, () => RestoreVersionCoreAsync(doc, version), whenClosed: false);
    }

    private async Task<bool> RestoreVersionCoreAsync(PreviewDocument doc, VersionInfo version)
    {
        await CommitPendingEditsOfAsync(doc).ConfigureAwait(true);
        await doc.UndoStack.WhenIdleAsync().ConfigureAwait(true);
        if (Versioning is not { } versioning || !versioning.CanRestore(doc))
        {
            return false;
        }

        if (doc.IsDirty)
        {
            AutoSaveResult? flushed = null;
            try
            {
                flushed = await versioning.FlushAsync(doc, AutoSaveTrigger.Idle).ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogWarning(ex, "Saving {Document} before the restore failed.", doc.DisplayName);
            }

            if (doc.IsDirty || flushed is not { Outcome: AutoSaveOutcome.Saved or AutoSaveOutcome.NotDirty })
            {
                var when = VersionText.When(version.CreatedAt, DateTimeOffset.Now, CultureInfo.CurrentCulture);
                if (Host?.XamlRoot is not { } root || !await VersionSheets.ConfirmDiscardChangesAsync(root, doc.DisplayName, when).ConfigureAwait(true))
                {
                    return false;
                }
            }

            if (!Session.IsOpen(doc) || !versioning.CanRestore(doc))
            {
                return false; // Closed or locked meanwhile.
            }
        }

        var previousPayload = doc.Payload;
        try
        {
            await versioning.RestoreAsync(doc, version.Id).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await ReportFailureAsync($"“{doc.DisplayName}” couldn’t be restored.", ex).ConfigureAwait(true);
            return false;
        }

        if (!ReferenceEquals(previousPayload, doc.Payload))
        {
            OnDocumentReloaded(doc, previousPayload as PdfDocState);
        }

        if (doc.Kind == DocumentKind.Scene3D)
        {
            OnScene3DRestored(doc, version);
        }

        RefreshState();
        Host?.Canvas?.Invalidate();
        _logger.LogInformation("Restored {Document} to version {Version} ({Reason}).", doc.DisplayName, version.Id.Value, version.Reason);
        return true;
    }

    /// <summary>
    /// The browser's "Restore a Copy": writes <paramref name="version"/> next to the file as
    /// "name (restored yyyy-MM-dd HHmm).ext" and opens it in a new tab.
    /// </summary>
    /// <param name="doc">The live document.</param>
    /// <param name="version">The version.</param>
    /// <returns><see langword="true"/> when the copy was written.</returns>
    internal async Task<bool> RestoreVersionCopyAsync(PreviewDocument doc, VersionInfo version)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(version);
        if (Versioning is not { } versioning || !(versioning.CanBrowse(doc) || versioning.CanWritePreviousCopy(doc)))
        {
            return false;
        }

        string path;
        try
        {
            path = await versioning.RestoreCopyAsync(doc, version.Id).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await ReportFailureAsync($"A copy of “{doc.DisplayName}” couldn’t be restored.", ex).ConfigureAwait(true);
            return false;
        }

        _logger.LogInformation("Restored a copy of version {Version} to {Path}.", version.Id.Value, path);
        await OpenFilesAsync([path], groupImages: false).ConfigureAwait(true);
        return true;
    }

    /// <summary>
    /// Gets a value indicating whether File › Revert To can only bring back the previous version of the active 3D document as a
    /// copy (a forked copy, an import saved as USD or a multi-layer stage; single-file USD scenes are restored in place).
    /// </summary>
    public bool CanRestorePreviousCopy => Versioning?.CanRestorePreviousCopy(_document) == true;

    /// <summary>Gets a value indicating whether File › Revert To › Previous Version (as a Copy) is offered for the active 3D document.</summary>
    public bool CanWritePreviousCopy => Versioning?.CanWritePreviousCopy(_document) == true;

    /// <summary>File › Revert To › Previous Version (as a Copy) for the active 3D document.</summary>
    /// <returns>A task.</returns>
    internal async Task RestorePreviousCopyAsync()
    {
        if (_document is not { } doc || Versioning is not { } versioning || !versioning.CanWritePreviousCopy(doc))
        {
            return;
        }

        VersionInfo? previous;
        try
        {
            previous = await versioning.FindPreviousVersionAsync(doc).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await ReportFailureAsync("The versions of this document couldn’t be read.", ex).ConfigureAwait(true);
            return;
        }

        if (previous is null)
        {
            await ShowMessageAsync("There’s no earlier version of this document yet.", "A version is stored each time you save changes to the file.").ConfigureAwait(true);
            return;
        }

        await RestoreVersionCopyAsync(doc, previous).ConfigureAwait(true);
    }

    /// <summary>File › Revert To › Last Opened / Last Saved for the active document.</summary>
    /// <param name="mark"><see cref="VersionMark.LastOpened"/> or <see cref="VersionMark.LastSaved"/>.</param>
    /// <returns>A task.</returns>
    internal async Task RevertToAsync(VersionMark mark)
    {
        if (_document is not { } doc || Versioning is not { } versioning || !versioning.CanRestore(doc))
        {
            return;
        }

        VersionInfo? target;
        try
        {
            target = await versioning.FindRevertTargetAsync(doc, mark).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await ReportFailureAsync("The versions of this document couldn’t be read.", ex).ConfigureAwait(true);
            return;
        }

        if (target is null)
        {
            var (title, detail) = mark == VersionMark.LastOpened
                ? ("There’s no Last Opened version of this document yet.", "It is stored a moment after the document opens. Use Browse All Versions… to see every stored version.")
                : versioning.IsAutoSaveDefault && VersioningShell.IsAutoSaveMode(doc)
                    ? ("There’s no saved version of this document yet.", "In Auto-Save mode, choose File › Save a Version (Ctrl+S) to keep a version you can revert to.")
                    : ("There’s no Last Saved version of this document yet.", "It is stored when you save. Use Browse All Versions… to see every stored version.");
            await ShowMessageAsync(title, detail).ConfigureAwait(true);
            return;
        }

        await RestoreVersionAsync(doc, target).ConfigureAwait(true);
    }

    /// <summary>Starts tracking a newly opened document (Last Opened snapshot, default save behaviour, Auto-Save).</summary>
    /// <param name="document">The document.</param>
    private void RegisterVersioning(PreviewDocument document)
    {
        try
        {
            Versioning?.Register(document);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Version tracking of {Document} could not start.", document.DisplayName);
        }

        WatchReducedDepth(document);
    }

    /// <summary>Stops tracking a document that is about to be disposed.</summary>
    /// <param name="document">The document.</param>
    private void UnregisterVersioning(PreviewDocument document)
    {
        UnwatchReducedDepth(document);
        try
        {
            _versioning?.Unregister(document);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Version tracking of {Document} could not stop cleanly.", document.DisplayName);
        }
    }

    /// <summary>
    /// Ctrl+S in Auto-Save mode: saves now and keeps a "Save a Version" version. Returns <see langword="null"/> when the
    /// explicit save path must run instead (explicit-save mode, no file yet, staged redactions, or Auto-Save is blocked).
    /// </summary>
    /// <param name="doc">The document.</param>
    /// <returns>The outcome, or <see langword="null"/> when the explicit save has to run.</returns>
    private async Task<DocumentSaveOutcome?> TrySaveVersionAsync(PreviewDocument doc)
    {
        if (Versioning is not { } versioning || !VersioningShell.IsAutoSaveMode(doc) || doc.FilePath is null || VersioningShell.HasStagedRedactions(doc))
        {
            return null;
        }

        var result = await versioning.FlushAsync(doc, AutoSaveTrigger.Manual).ConfigureAwait(true);
        switch (result)
        {
            case null:
            case { Outcome: AutoSaveOutcome.Blocked }:
                return null;
            case { Outcome: AutoSaveOutcome.Failed }:
                await ReportFailureAsync($"“{doc.DisplayName}” couldn’t be saved.", result.Error ?? new IOException("The file could not be written.")).ConfigureAwait(true);
                return DocumentSaveOutcome.Failed;
            default:
                _logger.LogInformation("Saved a version of {Document}.", doc.DisplayName);
                return DocumentSaveOutcome.Saved;
        }
    }

    /// <summary>
    /// Closing an edited Auto-Save document saves it silently (no "Save changes?" prompt). Returns <see langword="false"/>
    /// when the user must be asked: explicit-save mode, no file, staged redactions, or the save failed.
    /// </summary>
    /// <param name="doc">The document.</param>
    /// <returns><see langword="true"/> when the document may close without a prompt.</returns>
    private async Task<bool> TryAutoSaveOnCloseAsync(PreviewDocument doc)
    {
        if (!doc.IsDirty)
        {
            return true;
        }

        if (Versioning is not { } versioning || !VersioningShell.IsAutoSaveMode(doc) || doc.FilePath is null || VersioningShell.HasStagedRedactions(doc))
        {
            return false;
        }

        try
        {
            var result = await versioning.FlushAsync(doc, AutoSaveTrigger.Closing).ConfigureAwait(true);
            if (result is { Outcome: AutoSaveOutcome.Saved or AutoSaveOutcome.NotDirty } && !doc.IsDirty)
            {
                return true;
            }

            _logger.LogWarning("Auto-Save of {Document} on close did not complete ({Outcome}); asking the user.", doc.DisplayName, result?.Outcome);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Auto-Save of {Document} on close failed; asking the user.", doc.DisplayName);
        }

        return false;
    }

    /// <summary>The window was deactivated: Auto-Save documents with changes save now.</summary>
    /// <returns>A task.</returns>
    internal Task FlushOnDeactivateAsync()
        => _versioning is { } versioning ? versioning.FlushDocumentsAsync(Session.AllDocuments.ToArray(), AutoSaveTrigger.Deactivated) : Task.CompletedTask;

    private void DisposeVersioning()
    {
        if (_versioning is not null)
        {
            _versioning.StatusChanged -= OnVersioningStatusChanged;
            _versioning.AutoSaveFailed -= OnAutoSaveFailed;
        }
    }

    private void OnVersioningStatusChanged(object? sender, PreviewDocument e)
    {
        if (ReferenceEquals(e, _document))
        {
            OnPropertyChanged(nameof(Subtitle));
            OnPropertyChanged(nameof(IsAutoSaveMode));
            OnPropertyChanged(nameof(SaveMenuText));
        }
    }
}
