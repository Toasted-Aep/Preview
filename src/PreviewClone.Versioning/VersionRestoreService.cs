using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.Documents;
using PreviewClone.Versioning.Internal;

namespace PreviewClone.Versioning;

/// <summary>
/// The Version History browser's actions (M3-DESIGN §8). <b>Restore</b>: the file's current state is snapshotted as
/// <see cref="VersionMark.BeforeRestore"/> — and, unlike the pre-save snapshot, a failure here <b>aborts</b> the restore
/// with an <see cref="IOException"/> and leaves the file untouched, because Restore is destructive and the confirmation
/// promises the current file is kept — then the version is written over the file atomically
/// (<see cref="IVersionStore.RestoreAsync"/>: verified temp copy + <see cref="File.Replace(string, string, string?)"/>), the
/// chain is re-keyed to the replaced file, and the document is reloaded with
/// <see cref="IDocumentPersistenceService.RevertAsync"/> (undo history cleared), then <see cref="Restored"/> is raised.
/// Should that reload fail, the kept state is written back over the file and the document is reloaded from it, so a failed
/// restore leaves the file as it was (an <see cref="IOException"/> reports it). 3D scenes are kept and reloaded the same way.
/// Unsaved in-memory edits are discarded, so in Auto-Save mode flush first. <b>Restore a Copy</b> writes
/// "name (restored yyyy-MM-dd HHmm).ext" next to the file and returns its path for the caller to open.
/// Restores are serialised with saves and Auto-Save flushes of the same document. Call from the UI thread: the reload
/// runs on the caller's synchronization context.
/// </summary>
public sealed class VersionRestoreService
{
    private readonly IVersionStore _store;
    private readonly IFileIdentityService _identity;
    private readonly IDocumentPersistenceService? _persistence;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;

    /// <summary>Initializes a new instance of the <see cref="VersionRestoreService"/> class.</summary>
    /// <param name="store">The Version Store.</param>
    /// <param name="tracker">Kept for source compatibility and ignored: the Before Restore snapshot goes straight to <paramref name="store"/> so that its failure can cancel the restore.</param>
    /// <param name="identity">The file identity service; <see cref="NtfsFileIdentityService"/> when omitted.</param>
    /// <param name="persistence">The persistence service used to reload the document; without it the caller reloads.</param>
    /// <param name="timeProvider">The clock for copy names; <see cref="TimeProvider.System"/> when omitted.</param>
    /// <param name="logger">The logger.</param>
    public VersionRestoreService(
        IVersionStore store,
        IVersionTracker? tracker = null,
        IFileIdentityService? identity = null,
        IDocumentPersistenceService? persistence = null,
        TimeProvider? timeProvider = null,
        ILogger<VersionRestoreService>? logger = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _ = tracker;
        _identity = identity ?? new NtfsFileIdentityService();
        _persistence = persistence;
        _time = timeProvider ?? TimeProvider.System;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
    }

    /// <summary>Raised after a successful <see cref="RestoreAsync"/> (on the caller's context).</summary>
    public event EventHandler<VersionRestoreResult>? Restored;

    /// <summary>Builds the file name of a restored copy: "name (restored yyyy-MM-dd HHmm).ext".</summary>
    /// <param name="originalPath">The original file.</param>
    /// <param name="localTime">The local time stamped into the name.</param>
    /// <returns>The file name (without directory).</returns>
    public static string BuildRestoredCopyName(string originalPath, DateTimeOffset localTime)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(originalPath);
        var name = Path.GetFileNameWithoutExtension(originalPath);
        var extension = Path.GetExtension(originalPath);
        return string.Create(CultureInfo.InvariantCulture, $"{name} (restored {localTime:yyyy-MM-dd HHmm}){extension}");
    }

    /// <summary>Replaces the document's file with a version and reloads the document.</summary>
    /// <param name="document">The document (must have a file and not be read-only).</param>
    /// <param name="version">The version to restore.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The outcome.</returns>
    /// <exception cref="InvalidOperationException">The document has no file or is read-only.</exception>
    /// <exception cref="KeyNotFoundException">No such version.</exception>
    /// <exception cref="IOException">The file's current state could not be kept in the Version Store; nothing was changed.</exception>
    public async Task<VersionRestoreResult> RestoreAsync(PreviewDocument document, VersionId version, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        var path = document.FilePath;
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException("Only a document with a file can be restored.");
        }

        if (document.IsReadOnly)
        {
            throw new InvalidOperationException("A read-only document cannot be restored.");
        }

        var info = await _store.GetAsync(version, ct).ConfigureAwait(true)
            ?? throw new KeyNotFoundException(string.Create(CultureInfo.InvariantCulture, $"Version {version.Value} does not exist."));
        bool reloaded;
        using (await DocumentSaveGate.EnterAsync(document, ct).ConfigureAwait(true))
        {
            var kept = await KeepCurrentStateAsync(document, path, ct).ConfigureAwait(true);
            var previous = await Task.Run(() => _identity.TryGetIdentity(path), ct).ConfigureAwait(true);
            await Task.Run(() => _store.RestoreAsync(version, path, ct), ct).ConfigureAwait(true);
            await RebindAsync(previous, path).ConfigureAwait(true);

            reloaded = false;
            if (_persistence is not null)
            {
                try
                {
                    await _persistence.RevertAsync(document, CancellationToken.None).ConfigureAwait(true);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    await RollBackAsync(document, path, kept, ex).ConfigureAwait(true);
                    throw new IOException(
                        kept is null
                            ? "The restored version could not be opened. " + ex.Message
                            : "The restored version could not be opened, so the file was put back as it was. " + ex.Message,
                        ex);
                }

                reloaded = true;
            }
        }

        _logger.LogInformation("Restored version {Version} of {Path}.", version.Value, path);
        var result = new VersionRestoreResult(document, info, path, reloaded);
        Restored?.Invoke(this, result);
        return result;
    }

    /// <summary>
    /// Stores the file's current content as Before Restore (or marks the identical newest version) and throws when that
    /// is not possible while the file exists, so a restore never destroys content that is not in the store.
    /// </summary>
    /// <returns>The version that holds the file's current content, or <see langword="null"/> when there is no file.</returns>
    private async Task<VersionInfo?> KeepCurrentStateAsync(PreviewDocument document, string path, CancellationToken ct)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        VersionInfo? kept;
        try
        {
            kept = await Task.Run(
                () => _store.SnapshotAsync(new VersionSnapshotRequest(path, VersionReasons.BeforeRestore, VersionMark.BeforeRestore, SkipIfUnchanged: true, document.Kind), ct),
                ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The Before Restore snapshot of {Path} failed; the restore was cancelled.", path);
            throw new IOException("The file as it is now could not be kept in Version History, so it was not replaced. " + ex.Message, ex);
        }

        if (kept is null && File.Exists(path))
        {
            throw new IOException("The file as it is now could not be kept in Version History, so it was not replaced.");
        }

        return kept;
    }

    /// <summary>Re-keys the chain after the app replaced the file (failures are logged).</summary>
    private async Task RebindAsync(FileIdentity? previous, string path)
    {
        if (previous is not { } identity || _store is not IVersionChainRebinder rebinder)
        {
            return;
        }

        try
        {
            await Task.Run(() => rebinder.RebindIdentityAsync(identity, path, CancellationToken.None), CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not re-key the version chain of {Path} after the restore.", path);
        }
    }

    /// <summary>
    /// After a reload failed: writes the kept state back over the file and reloads the document from it, so the file and the
    /// document agree again. Failures are logged (the caller reports the original error).
    /// </summary>
    private async Task RollBackAsync(PreviewDocument document, string path, VersionInfo? kept, Exception failure)
    {
        _logger.LogWarning(failure, "Reloading {Path} after the restore failed; putting the previous file back.", path);
        if (kept is null)
        {
            return;
        }

        try
        {
            var previous = await Task.Run(() => _identity.TryGetIdentity(path), CancellationToken.None).ConfigureAwait(true);
            await Task.Run(() => _store.RestoreAsync(kept.Id, path, CancellationToken.None), CancellationToken.None).ConfigureAwait(true);
            await RebindAsync(previous, path).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogError(ex, "The previous content of {Path} could not be put back after a failed restore; it is version {Version} in Version History.", path, kept.Id.Value);
            return;
        }

        try
        {
            await _persistence!.RevertAsync(document, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogError(ex, "{Document} could not be reloaded from its file after a failed restore.", document.DisplayName);
        }
    }

    /// <summary>Writes a version next to the document's file as "name (restored yyyy-MM-dd HHmm).ext".</summary>
    /// <param name="document">The document.</param>
    /// <param name="version">The version.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The path of the new file (open it).</returns>
    /// <exception cref="InvalidOperationException">The document has no file.</exception>
    public Task<string> RestoreCopyAsync(PreviewDocument document, VersionId version, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        return string.IsNullOrWhiteSpace(document.FilePath)
            ? throw new InvalidOperationException("Only a document with a file can be restored.")
            : RestoreCopyAsync(document.FilePath, version, ct);
    }

    /// <summary>Writes a version next to <paramref name="originalPath"/> as "name (restored yyyy-MM-dd HHmm).ext" (never overwriting a file: " (2)", " (3)", … are appended).</summary>
    /// <param name="originalPath">The file the version belongs to.</param>
    /// <param name="version">The version.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The path of the new file.</returns>
    public async Task<string> RestoreCopyAsync(string originalPath, VersionId version, CancellationToken ct = default)
    {
        var full = VersionPaths.Normalize(originalPath);
        var directory = Path.GetDirectoryName(full) ?? throw new ArgumentException("The file needs a directory.", nameof(originalPath));
        var name = BuildRestoredCopyName(full, _time.GetLocalNow());
        var target = Path.Combine(directory, name);
        for (var n = 2; File.Exists(target); n++)
        {
            target = Path.Combine(directory, string.Create(CultureInfo.InvariantCulture, $"{Path.GetFileNameWithoutExtension(name)} ({n}){Path.GetExtension(name)}"));
        }

        await Task.Run(() => _store.RestoreAsync(version, target, ct), ct).ConfigureAwait(false);
        return target;
    }
}
