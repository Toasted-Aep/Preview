using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PreviewClone.App.Helpers;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.Abstractions.Preferences;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Versioning;
using PreviewClone.Versioning;

namespace PreviewClone.App.Versions;

/// <summary>The save state shown in the title block's subtitle (M3-DESIGN §8).</summary>
internal enum DocumentSaveStatus
{
    /// <summary>Nothing to show (unchanged since open, or saved explicitly).</summary>
    None,

    /// <summary>The document has changes that are not on disk yet.</summary>
    Edited,

    /// <summary>Auto-Save wrote the latest changes.</summary>
    Saved,
}

/// <summary>
/// The shell side of the local Version Store and Auto-Save (M3-DESIGN §8), shared by every window. It applies the
/// Settings › General "Default Save Behaviour" to open documents, reports opens/closes to the <see cref="IVersionTracker"/>
/// (Last Opened snapshots), attaches Auto-Save documents to the <see cref="IAutoSaveCoordinator"/> and detaches them while
/// they hold staged redactions (those always need the explicit permanent-redaction confirmation), tracks the
/// "Edited"/"Saved" subtitle state, and fronts the Version Store and <see cref="VersionRestoreService"/> for File › Revert To
/// and the Version History browser. Single-file USD scenes edited in place are browsed and restored in place like PDFs and
/// images (a 3D version is opened read-only once before it replaces the file); other 3D documents with a file can only
/// bring back an earlier version as a copy. All members are called on the UI thread.
/// </summary>
internal sealed class VersioningShell : IDisposable
{
    private readonly IServiceProvider _services;
    private readonly IPreferencesStore _preferences;
    private readonly IVersionTracker _tracker;
    private readonly IAutoSaveCoordinator? _coordinator;
    private readonly IVersionStore? _store;
    private readonly VersionRestoreService? _restore;
    private readonly ILogger _logger;
    private readonly Dictionary<PreviewDocument, Entry> _entries = new(ReferenceEqualityComparer.Instance);
    private bool _autoSaveDefault;
    private bool? _autoSaveOverride;

    /// <summary>Initializes a new instance of the <see cref="VersioningShell"/> class.</summary>
    /// <param name="services">The root service provider (the versioning services are optional).</param>
    /// <param name="preferences">The preferences store.</param>
    /// <param name="logger">The logger.</param>
    public VersioningShell(IServiceProvider services, IPreferencesStore preferences, ILogger<VersioningShell> logger)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _preferences = preferences ?? throw new ArgumentNullException(nameof(preferences));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _tracker = TryResolve<IVersionTracker>(services) ?? NullVersionTracker.Instance;
        _store = TryResolve<IVersionStore>(services);
        _restore = TryResolve<VersionRestoreService>(services);
        _coordinator = TryResolve<IAutoSaveCoordinator>(services);
        if (_coordinator is not null)
        {
            // Only Auto-Save documents are ever attached, so the coordinator itself stays enabled.
            _coordinator.Enabled = true;
            _coordinator.Flushed += OnFlushed;
        }

        _autoSaveDefault = preferences.Current.IsAutoSaveDefault;
        _preferences.Changed += OnPreferencesChanged;
    }

    /// <summary>Raised (on the UI thread) when a document's <see cref="GetStatus"/> may have changed.</summary>
    public event EventHandler<PreviewDocument>? StatusChanged;

    /// <summary>Raised (on the UI thread) when an Auto-Save flush failed; the document stays dirty.</summary>
    public event EventHandler<AutoSaveEventArgs>? AutoSaveFailed;

    /// <summary>Gets a value indicating whether the Version Store is available (File › Revert To, Version History).</summary>
    public bool IsVersionStoreAvailable => _store is not null;

    /// <summary>Gets a value indicating whether new and open documents use Auto-Save (preference or run override).</summary>
    public bool IsAutoSaveDefault => _coordinator is not null && (_autoSaveOverride ?? _autoSaveDefault);

    /// <summary>Gets the persistence mode an editable document uses (unlocking a locked document returns to it).</summary>
    public PersistenceMode EditableMode => IsAutoSaveDefault ? PersistenceMode.AutoSaveWithLocalSnapshots : PersistenceMode.ExplicitSave;

    /// <summary>Returns whether <paramref name="document"/> is in Auto-Save mode.</summary>
    /// <param name="document">The document.</param>
    /// <returns><see langword="true"/> for <see cref="PersistenceMode.AutoSaveWithLocalSnapshots"/>.</returns>
    public static bool IsAutoSaveMode(PreviewDocument? document) => document?.PersistenceMode == PersistenceMode.AutoSaveWithLocalSnapshots;

    /// <summary>
    /// Returns whether a PDF holds staged (not yet applied) redactions: overlay redaction items or
    /// <see cref="PdfDocState.StagedRedactions"/>. Such documents are never auto-saved.
    /// </summary>
    /// <param name="document">The document.</param>
    /// <returns><see langword="true"/> when a save would apply redactions permanently.</returns>
    public static bool HasStagedRedactions(PreviewDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.Payload is not PdfDocState pdf)
        {
            return false;
        }

        if (pdf.StagedRedactions.Count > 0)
        {
            return true;
        }

        return document.Overlay is PreviewClone.Overlay.OverlaySceneGraph graph
            ? graph.Items.Any(i => i is PreviewClone.Overlay.Model.StagedRedactionItem)
            : document.Overlay.ToAnnotationRecords().Any(r => r.Kind == AnnotationKind.Redact);
    }

    /// <summary>Overrides the Auto-Save preference for this run only (screenshot/test switch <c>--save-behaviour</c>).</summary>
    /// <param name="autoSave"><see langword="true"/> for Auto-Save, <see langword="false"/> for explicit save, <see langword="null"/> to follow the preference.</param>
    public void OverrideAutoSaveDefault(bool? autoSave)
    {
        _autoSaveOverride = autoSave;
        ApplyModeToOpenDocuments();
    }

    /// <summary>
    /// Starts tracking an opened document: applies the default save behaviour, records the Last Opened snapshot (off the
    /// UI thread) and, once that finished, attaches it to Auto-Save when it is in Auto-Save mode.
    /// </summary>
    /// <param name="document">The document (opened from a file, the clipboard or a restored copy).</param>
    public void Register(PreviewDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.IsDisposed || _entries.ContainsKey(document))
        {
            return;
        }

        if (IsAutoSaveDefault && document.PersistenceMode == PersistenceMode.ExplicitSave)
        {
            document.PersistenceMode = PersistenceMode.AutoSaveWithLocalSnapshots;
        }

        var entry = new Entry(this, document);
        _entries.Add(document, entry);
        document.PropertyChanged += entry.OnDocumentPropertyChanged;
        document.UndoStack.StateChanged += entry.OnUndoStateChanged;
        document.Overlay.Changed += entry.OnOverlayChanged;
        _ = TrackOpenAsync(entry);
    }

    /// <summary>Stops tracking a document that is about to be disposed (detaches Auto-Save, tells the tracker).</summary>
    /// <param name="document">The document.</param>
    public void Unregister(PreviewDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!_entries.Remove(document, out var entry))
        {
            return;
        }

        entry.Detach();
        try
        {
            _tracker.OnDocumentClosed(document);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "The version tracker failed on closing {Document}.", document.DisplayName);
        }
    }

    /// <summary>Returns the subtitle save state of a document.</summary>
    /// <param name="document">The document, or <see langword="null"/>.</param>
    /// <returns>The state.</returns>
    public DocumentSaveStatus GetStatus(PreviewDocument? document)
    {
        if (document is null)
        {
            return DocumentSaveStatus.None;
        }

        if (document.IsDirty)
        {
            return DocumentSaveStatus.Edited;
        }

        return IsAutoSaveMode(document) && _entries.TryGetValue(document, out var entry) && entry.AutoSaved
            ? DocumentSaveStatus.Saved
            : DocumentSaveStatus.None;
    }

    /// <summary>
    /// Flushes an Auto-Save document now (close, Save a Version, before a restore). Returns <see langword="null"/> when the
    /// document is not in Auto-Save mode (the caller uses the explicit save path).
    /// </summary>
    /// <param name="document">The document.</param>
    /// <param name="trigger">Why the flush runs (<see cref="AutoSaveTrigger.Manual"/> also stores a "Save a Version" version).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The outcome, or <see langword="null"/>.</returns>
    public async Task<AutoSaveResult?> FlushAsync(PreviewDocument document, AutoSaveTrigger trigger, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (_coordinator is null || !IsAutoSaveMode(document))
        {
            return null;
        }

        if (HasStagedRedactions(document))
        {
            return new AutoSaveResult(AutoSaveOutcome.Blocked, AutoSaveBlockReason.StagedRedactions);
        }

        if (_entries.TryGetValue(document, out var entry) && !entry.OpenTracked)
        {
            // Let the Last Opened snapshot finish first so it records the opened state, not the edited one.
            await entry.OpenSnapshot.WaitAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(true);
        }

        return await _coordinator.FlushAsync(document, trigger, ct).ConfigureAwait(true);
    }

    /// <summary>Flushes every dirty Auto-Save document of a window (window deactivated). Never throws.</summary>
    /// <param name="documents">The window's documents.</param>
    /// <param name="trigger">The trigger.</param>
    /// <returns>A task.</returns>
    public async Task FlushDocumentsAsync(IReadOnlyList<PreviewDocument> documents, AutoSaveTrigger trigger)
    {
        ArgumentNullException.ThrowIfNull(documents);
        foreach (var document in documents)
        {
            if (document.IsDisposed || !document.IsDirty || !_entries.TryGetValue(document, out var entry) || !entry.IsAttached)
            {
                continue;
            }

            try
            {
                await FlushAsync(document, trigger).ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogWarning(ex, "Auto-Save of {Document} on {Trigger} failed.", document.DisplayName, trigger);
            }
        }
    }

    /// <summary>
    /// Returns whether the Version History of a document can be browsed: a PDF, an image or a single-file USD scene edited in
    /// place (not a forked copy, an import or a multi-layer stage), with a file.
    /// </summary>
    /// <param name="document">The document.</param>
    /// <returns><see langword="true"/> when versions can be listed.</returns>
    public bool CanBrowse(PreviewDocument? document)
        => _store is not null
           && document is { IsDisposed: false }
           && !string.IsNullOrWhiteSpace(document.FilePath)
           && (document.Kind is DocumentKind.Pdf or DocumentKind.Image || IsInPlaceScene(document));

    /// <summary>Returns whether a version can be restored over a document's file (and the open document reloaded from it).</summary>
    /// <param name="document">The document.</param>
    /// <returns><see langword="true"/> when Revert To / Restore are available.</returns>
    public bool CanRestore(PreviewDocument? document)
        => _restore is not null && CanBrowse(document) && !document!.IsReadOnly
           && (document.Kind != DocumentKind.Scene3D || SessionOf(document)?.CanReloadFromDisk == true);

    /// <summary>
    /// Returns whether an earlier version of a 3D document can only be written as a copy: a 3D document with a file whose
    /// versions cannot be browsed and restored in place (a forked copy, an import saved as USD, a multi-layer stage).
    /// </summary>
    /// <param name="document">The document.</param>
    /// <returns><see langword="true"/> for such a 3D document.</returns>
    public bool CanRestorePreviousCopy(PreviewDocument? document)
        => _store is not null && _restore is not null && document is { IsDisposed: false, Kind: DocumentKind.Scene3D }
           && !string.IsNullOrWhiteSpace(document.FilePath) && !CanBrowse(document);

    /// <summary>
    /// Returns whether File › Revert To › Previous Version (as a Copy) can write the newest earlier version of a 3D document next
    /// to its file (every 3D document with a file; it is the only Revert To choice for those that <see cref="CanBrowse"/> refuses).
    /// </summary>
    /// <param name="document">The document.</param>
    /// <returns><see langword="true"/> for a 3D document with a file.</returns>
    public bool CanWritePreviousCopy(PreviewDocument? document)
        => _store is not null && _restore is not null && document is { IsDisposed: false, Kind: DocumentKind.Scene3D } && !string.IsNullOrWhiteSpace(document.FilePath);

    /// <summary>
    /// Returns whether a 3D document is a single-file USD scene (usd/usda/usdc/usdz, one layer) edited in place: the 3D documents
    /// whose versions are browsed and restored like PDFs and images (M4-DESIGN §1 Versioning).
    /// </summary>
    /// <param name="document">The document.</param>
    /// <returns><see langword="true"/> for such a scene.</returns>
    public static bool IsInPlaceScene(PreviewDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return document.Kind == DocumentKind.Scene3D
               && AutoSaveEligibility.IsSingleFileUsd(document)
               && document.PersistenceMode != PersistenceMode.CopyOnEditForked;
    }

    /// <summary>Finds the newest stored version that differs from the file on disk (the content before the last save).</summary>
    /// <param name="document">The document.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The version, or <see langword="null"/> when there is none.</returns>
    public async Task<VersionInfo?> FindPreviousVersionAsync(PreviewDocument document, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        var versions = await ListVersionsAsync(document, ct).ConfigureAwait(true);
        var onDisk = await HashFileAsync(document.FilePath, ct).ConfigureAwait(true);
        return versions.FirstOrDefault(v => !string.Equals(v.ContentHash, onDisk, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Lists the versions of a document's file, newest first.</summary>
    /// <param name="document">The document.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The versions (empty without a store or file).</returns>
    public async Task<IReadOnlyList<VersionInfo>> ListVersionsAsync(PreviewDocument document, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (_store is not { } store || document.FilePath is not { } path)
        {
            return [];
        }

        var versions = await Task.Run(() => store.ListAsync(path, ct), ct).ConfigureAwait(true);
        return [.. versions.OrderByDescending(v => v.CreatedAt).ThenByDescending(v => v.Id.Value)];
    }

    /// <summary>
    /// Finds the version File › Revert To offers. <see cref="VersionMark.LastOpened"/> is this session's opened state.
    /// <see cref="VersionMark.LastSaved"/> in explicit-save mode is the file as it is on disk (the last save, or a restore
    /// made since), so reverting discards the unsaved changes; in Auto-Save mode, where every flush is also a save, it is the
    /// newest "Save a Version" (<see cref="VersionMark.Manual"/>).
    /// </summary>
    /// <param name="document">The document.</param>
    /// <param name="mark">The requested mark.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The version, or <see langword="null"/> when there is none.</returns>
    public async Task<VersionInfo?> FindRevertTargetAsync(PreviewDocument document, VersionMark mark, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!CanBrowse(document))
        {
            return null;
        }

        var autoSave = IsAutoSaveMode(document);
        var effective = mark == VersionMark.LastSaved && autoSave ? VersionMark.Manual : mark;
        if (effective == VersionMark.LastOpened && _tracker is VersionTracker tracker)
        {
            return await tracker.FindMarkedVersionAsync(document, VersionMark.LastOpened, ct).ConfigureAwait(true);
        }

        var versions = await ListVersionsAsync(document, ct).ConfigureAwait(true);
        var marked = versions.FirstOrDefault(v => v.Mark == effective);
        if (effective != VersionMark.LastSaved)
        {
            return marked;
        }

        // A restore (or another app) may have replaced the file since the last save: the file on disk is what was saved.
        var onDiskHash = await HashFileAsync(document.FilePath, ct).ConfigureAwait(true);
        var onDisk = onDiskHash is null ? null : versions.FirstOrDefault(v => string.Equals(v.ContentHash, onDiskHash, StringComparison.OrdinalIgnoreCase));
        if (onDisk is null && onDiskHash is not null && document.Kind == DocumentKind.Scene3D)
        {
            // A 3D session stores the state before each save, not after it: the saved file is kept now.
            onDisk = await KeepSavedSceneAsync(document.FilePath!, ct).ConfigureAwait(true);
        }

        return onDisk ?? marked;
    }

    /// <summary>Stores a scene file as it is on disk (its last save) as <see cref="VersionMark.LastSaved"/>; <see langword="null"/> on failure.</summary>
    private async Task<VersionInfo?> KeepSavedSceneAsync(string path, CancellationToken ct)
    {
        if (_store is not { } store)
        {
            return null;
        }

        try
        {
            return await Task.Run(
                () => store.SnapshotAsync(new VersionSnapshotRequest(path, VersionReasons.Saved, VersionMark.LastSaved, SkipIfUnchanged: true, DocumentKind.Scene3D), ct),
                ct).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            _logger.LogWarning(ex, "The saved state of {Path} could not be kept for Revert To.", path);
            return null;
        }
    }

    /// <summary>Returns the 3D session of a document, or <see langword="null"/>.</summary>
    private IScene3DSession? SessionOf(PreviewDocument document)
    {
        try
        {
            return _services.GetService<IScene3DEngine>()?.GetSession(document);
        }
        catch (Exception ex) when (ex is ArgumentException or ObjectDisposedException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Computes the lower-case hex SHA-256 of a file off the UI thread (the Version Store's content hash).</summary>
    /// <param name="path">The file, or <see langword="null"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The hash, or <see langword="null"/> when the file cannot be read.</returns>
    internal static async Task<string?> HashFileAsync(string? path, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        try
        {
            return await Task.Run(
                async () =>
                {
                    var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    await using (stream.ConfigureAwait(false))
                    {
                        return Convert.ToHexStringLower(await System.Security.Cryptography.SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
                    }
                },
                ct).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Copies a version into <paramref name="targetPath"/> (for the read-only preview).</summary>
    /// <param name="version">The version.</param>
    /// <param name="targetPath">The file to create.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    /// <exception cref="InvalidOperationException">No Version Store is available.</exception>
    public async Task ExtractAsync(VersionInfo version, string targetPath, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        var store = _store ?? throw new InvalidOperationException("The Version Store is not available.");
        await Task.Run(
            async () =>
            {
                var source = await store.OpenReadAsync(version.Id, ct).ConfigureAwait(false);
                await using (source.ConfigureAwait(false))
                {
                    var target = new FileStream(targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
                    await using (target.ConfigureAwait(false))
                    {
                        await source.CopyToAsync(target, ct).ConfigureAwait(false);
                    }
                }
            },
            ct).ConfigureAwait(true);
    }

    /// <summary>
    /// Restores a version over the document's file (Before Restore snapshot, atomic replace, reload, undo cleared).
    /// Unsaved changes are discarded: callers flush or confirm first.
    /// </summary>
    /// <param name="document">The document.</param>
    /// <param name="version">The version.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The outcome.</returns>
    /// <exception cref="InvalidOperationException">Restoring is not available.</exception>
    public async Task<VersionRestoreResult> RestoreAsync(PreviewDocument document, VersionId version, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        var restore = _restore ?? throw new InvalidOperationException("Restoring versions is not available in this build.");
        if (document.Kind == DocumentKind.Scene3D)
        {
            await ValidateSceneVersionAsync(document, version, ct).ConfigureAwait(true);
        }

        var result = await restore.RestoreAsync(document, version, ct).ConfigureAwait(true);
        if (_entries.TryGetValue(document, out var entry))
        {
            entry.AutoSaved = false;
            entry.Sync();
        }

        RaiseStatusChanged(document);
        return result;
    }

    /// <summary>
    /// Opens a 3D version read-only once before it replaces the scene's file, so a version that cannot be opened is refused with
    /// the file, the open scene and its undo history untouched.
    /// </summary>
    /// <exception cref="InvalidDataException">The version cannot be opened.</exception>
    private async Task ValidateSceneVersionAsync(PreviewDocument document, VersionId version, CancellationToken ct)
    {
        var store = _store ?? throw new InvalidOperationException("The Version Store is not available.");
        var engine = _services.GetService<IScene3DEngine>() ?? throw new NotSupportedException("The 3D engine is not available.");
        var info = await Task.Run(() => store.GetAsync(version, ct), ct).ConfigureAwait(true)
            ?? throw new KeyNotFoundException("This version no longer exists.");
        var tempRoot = Path.Combine((_services.GetService<Hosting.AppPaths>()?.TempFolder ?? Path.GetTempPath()), "Versions");
        var fileName = Path.GetFileName(document.FilePath) is { Length: > 0 } name ? name : document.DisplayName;
        try
        {
            await Scene3DVersionFiles.ValidateAsync(this, engine, info, fileName, tempRoot, ct).ConfigureAwait(true);
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException("This version can’t be opened, so the scene was left as it is. " + ex.Message, ex);
        }
    }

    /// <summary>
    /// Deletes every stored version of <paramref name="path"/> and the document's Last Opened link after content was
    /// permanently removed from the file outside the save path (an export with redactions or a password over it).
    /// Failures are logged.
    /// </summary>
    /// <param name="document">The open document whose file it is.</param>
    /// <param name="path">The file.</param>
    /// <returns>A task that completes when done.</returns>
    public async Task PurgeHistoryAsync(PreviewDocument document, string path)
    {
        ArgumentNullException.ThrowIfNull(document);
        try
        {
            await _tracker.PurgeHistoryAsync(document, path, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogError(ex, "Earlier versions of {Path} could not be removed; they remain in Version History.", path);
        }

        RaiseStatusChanged(document);
    }

    /// <summary>Writes a version next to the document's file as "name (restored yyyy-MM-dd HHmm).ext".</summary>
    /// <param name="document">The document.</param>
    /// <param name="version">The version.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The new file's path.</returns>
    /// <exception cref="InvalidOperationException">Restoring is not available.</exception>
    public Task<string> RestoreCopyAsync(PreviewDocument document, VersionId version, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        var restore = _restore ?? throw new InvalidOperationException("Restoring versions is not available in this build.");
        return restore.RestoreCopyAsync(document, version, ct);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _preferences.Changed -= OnPreferencesChanged;
        if (_coordinator is not null)
        {
            _coordinator.Flushed -= OnFlushed;
        }

        foreach (var entry in _entries.Values.ToArray())
        {
            entry.Detach();
        }

        _entries.Clear();
    }

    private static void OnUiThread(Action action)
    {
        if (UiThread.HasAccess)
        {
            action();
        }
        else
        {
            UiThread.Post(action);
        }
    }

    private T? TryResolve<T>(IServiceProvider services)
        where T : class
    {
        try
        {
            return services.GetService<T>();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "{Service} is unavailable; local versioning features that need it are off.", typeof(T).Name);
            return null;
        }
    }

    private async Task TrackOpenAsync(Entry entry)
    {
        var document = entry.Document;
        try
        {
            await Task.Run(() => _tracker.OnDocumentOpenedAsync(document)).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Recording the Last Opened version of {Document} failed.", document.DisplayName);
        }
        finally
        {
            OnUiThread(() =>
            {
                entry.OpenTracked = true;
                entry.CompleteOpenSnapshot();
                if (_entries.TryGetValue(document, out var current) && ReferenceEquals(current, entry))
                {
                    entry.Sync();
                }
            });
        }
    }

    private void OnPreferencesChanged(object? sender, PreviewPreferences e)
    {
        OnUiThread(() =>
        {
            if (_autoSaveDefault != e.IsAutoSaveDefault)
            {
                _autoSaveDefault = e.IsAutoSaveDefault;
                if (_autoSaveOverride is null)
                {
                    ApplyModeToOpenDocuments();
                }
            }
        });
    }

    private void ApplyModeToOpenDocuments()
    {
        var autoSave = IsAutoSaveDefault;
        foreach (var document in _entries.Keys.ToArray())
        {
            if (autoSave && document.PersistenceMode == PersistenceMode.ExplicitSave)
            {
                document.PersistenceMode = PersistenceMode.AutoSaveWithLocalSnapshots;
            }
            else if (!autoSave && document.PersistenceMode == PersistenceMode.AutoSaveWithLocalSnapshots)
            {
                document.PersistenceMode = PersistenceMode.ExplicitSave;
            }
        }

        _logger.LogInformation("Default save behaviour: {Mode}.", autoSave ? "Auto-Save" : "explicit Save");
    }

    private void OnFlushed(object? sender, AutoSaveEventArgs e)
    {
        OnUiThread(() =>
        {
            if (!_entries.TryGetValue(e.Document, out var entry))
            {
                return;
            }

            switch (e.Result.Outcome)
            {
                case AutoSaveOutcome.Saved:
                    entry.AutoSaved = true;
                    _logger.LogInformation("Auto-saved {Document} ({Trigger}).", e.Document.DisplayName, e.Trigger);
                    break;
                case AutoSaveOutcome.NotDirty when e.Trigger == AutoSaveTrigger.Manual:
                    entry.AutoSaved = true;
                    break;
                case AutoSaveOutcome.Failed:
                    entry.AutoSaved = false;
                    AutoSaveFailed?.Invoke(this, e);
                    break;
                case AutoSaveOutcome.Blocked:
                    _logger.LogDebug("Auto-Save of {Document} skipped: {Reason}.", e.Document.DisplayName, e.Result.BlockReason);
                    break;
            }

            RaiseStatusChanged(e.Document);
        });
    }

    private void RaiseStatusChanged(PreviewDocument document) => StatusChanged?.Invoke(this, document);

    /// <summary>Per-document state: Auto-Save attachment, Last Opened snapshot progress, "Saved" flag.</summary>
    private sealed class Entry(VersioningShell owner, PreviewDocument document)
    {
        private readonly TaskCompletionSource _openSnapshot = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private IDisposable? _attachment;

        public PreviewDocument Document { get; } = document;

        public bool OpenTracked { get; set; }

        public Task OpenSnapshot => _openSnapshot.Task;

        public bool AutoSaved { get; set; }

        public bool IsAttached => _attachment is not null;

        public void CompleteOpenSnapshot() => _openSnapshot.TrySetResult();

        public void OnDocumentPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is nameof(PreviewDocument.PersistenceMode) or nameof(PreviewDocument.Payload) or nameof(PreviewDocument.FilePath))
            {
                OnUiThread(Sync);
            }
        }

        public void OnUndoStateChanged(object? sender, EventArgs e) => OnUiThread(() =>
        {
            if (Document.IsDirty)
            {
                AutoSaved = false;
            }

            Sync();
            owner.RaiseStatusChanged(Document);
        });

        // Staged redactions are overlay items: detach as soon as one appears (before the undo stack reports the edit).
        public void OnOverlayChanged(object? sender, EventArgs e) => OnUiThread(Sync);

        public void Sync()
        {
            if (!owner._entries.TryGetValue(Document, out var current) || !ReferenceEquals(current, this))
            {
                return;
            }

            var attach = owner._coordinator is not null && OpenTracked && !Document.IsDisposed && IsAutoSaveMode(Document) && !HasStagedRedactions(Document);
            if (attach && _attachment is null)
            {
                _attachment = owner._coordinator!.Attach(Document);
            }
            else if (!attach && _attachment is not null)
            {
                _attachment.Dispose();
                _attachment = null;
                if (IsAutoSaveMode(Document) && HasStagedRedactions(Document))
                {
                    owner._logger.LogInformation("{Document} has staged redactions: Auto-Save is paused until they are saved explicitly or removed.", Document.DisplayName);
                }
            }
        }

        public void Detach()
        {
            Document.PropertyChanged -= OnDocumentPropertyChanged;
            Document.UndoStack.StateChanged -= OnUndoStateChanged;
            Document.Overlay.Changed -= OnOverlayChanged;
            _attachment?.Dispose();
            _attachment = null;
            _openSnapshot.TrySetResult();
        }
    }
}
