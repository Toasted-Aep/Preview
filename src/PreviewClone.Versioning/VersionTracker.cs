using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Versioning;
using PreviewClone.Versioning.Internal;

namespace PreviewClone.Versioning;

/// <summary>
/// The version-tracking hook (M3-DESIGN §8 "When snapshots are taken") over an <see cref="IVersionStore"/>:
/// <list type="bullet">
/// <item>first open of a document instance → <see cref="VersionMark.LastOpened"/> (stored only when the content differs from
/// the chain's newest version, which is otherwise marked) and protected from pruning until the document closes;</item>
/// <item>before a save overwrites a file → its current state (skipped when equal to the newest version), bounded by
/// <see cref="VersionTrackerOptions.BeforeSaveTimeout"/>;</item>
/// <item>after a successful save → the chain is re-keyed to the file's new id (atomic saves replace the file) and the new
/// state is stored as <see cref="VersionMark.LastSaved"/>;</item>
/// <item>before a restore → <see cref="VersionMark.BeforeRestore"/>.</item>
/// </list>
/// Store work runs on the thread pool; every failure is logged and swallowed (only cancellation of the caller's token
/// propagates), so opening and saving never fail because of versioning. Retention runs in the background after snapshots,
/// at most once per <see cref="VersionTrackerOptions.PruneInterval"/>. PDFs, images and single-file USD scenes are tracked (see
/// <see cref="IsTracked"/>).
/// </summary>
public sealed class VersionTracker : IVersionTracker, IAsyncDisposable
{
    private readonly IVersionStore _store;
    private readonly IFileIdentityService _identity;
    private readonly VersionTrackerOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<Guid, OpenDocument> _open = new();
    private readonly ConcurrentDictionary<string, FileIdentity> _pendingReplacements = new(StringComparer.Ordinal);
    private readonly Lock _maintenanceSync = new();
    private Task _maintenance = Task.CompletedTask;
    private DateTimeOffset? _lastPrune;
    private bool _disposed;

    /// <summary>Initializes a new instance of the <see cref="VersionTracker"/> class.</summary>
    /// <param name="store">The Version Store.</param>
    /// <param name="identity">The file identity service (re-keying after saves); <see cref="NtfsFileIdentityService"/> when omitted.</param>
    /// <param name="options">The options; defaults when omitted.</param>
    /// <param name="timeProvider">The clock (prune throttling, pre-save timeout); <see cref="TimeProvider.System"/> when omitted.</param>
    /// <param name="logger">The logger.</param>
    public VersionTracker(IVersionStore store, IFileIdentityService? identity = null, VersionTrackerOptions? options = null, TimeProvider? timeProvider = null, ILogger<VersionTracker>? logger = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _identity = identity ?? new NtfsFileIdentityService();
        _options = options ?? new VersionTrackerOptions();
        _time = timeProvider ?? TimeProvider.System;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
    }

    /// <summary>Gets the store the tracker writes to.</summary>
    public IVersionStore Store => _store;

    /// <summary>
    /// Returns whether a document's file is versioned on open and restore: a PDF, an image or a single-file USD scene (usd, usda,
    /// usdc, usdz with one layer; M4-DESIGN §1 Versioning) with a file path. A 3D scene's saves are snapshotted by its session,
    /// so <see cref="OnBeforeSaveAsync"/> and <see cref="OnAfterSaveAsync"/> leave 3D documents alone.
    /// </summary>
    /// <param name="document">The document.</param>
    /// <returns><see langword="true"/> when tracked.</returns>
    public static bool IsTracked(PreviewDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return (document.Kind is DocumentKind.Pdf or DocumentKind.Image || (document.Kind == DocumentKind.Scene3D && AutoSaveEligibility.IsSingleFileUsd(document)))
               && !string.IsNullOrWhiteSpace(document.FilePath);
    }

    /// <inheritdoc />
    public async Task OnDocumentOpenedAsync(PreviewDocument document, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!IsTracked(document))
        {
            return;
        }

        var entry = new OpenDocument();
        if (!_open.TryAdd(document.Id, entry))
        {
            return; // Only the first open of a document instance counts.
        }

        entry.AddPath(document.FilePath!);
        await GuardAsync<bool>("identity lookup", document.FilePath!, _ => { entry.AddIdentity(_identity.TryGetIdentity(document.FilePath!)); return Task.FromResult(true); }, ct).ConfigureAwait(false);
        var info = await GuardAsync(
            "Last Opened snapshot",
            document.FilePath!,
            token => _store.SnapshotAsync(new VersionSnapshotRequest(document.FilePath!, VersionReasons.Opened, VersionMark.LastOpened, SkipIfUnchanged: true, document.Kind), token),
            ct).ConfigureAwait(false);
        if (info is not null)
        {
            entry.LastOpened = info.Id;
        }

        ScheduleMaintenance();
    }

    /// <inheritdoc />
    public async Task OnBeforeSaveAsync(PreviewDocument document, string targetPath, string reason = VersionReasons.BeforeSave, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.Kind == DocumentKind.Scene3D || TryNormalize(targetPath) is not { } full)
        {
            return;
        }

        reason = string.IsNullOrWhiteSpace(reason) ? VersionReasons.BeforeSave : reason;
        using var timeout = new CancellationTokenSource(_options.BeforeSaveTimeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            await Task.Run(
                async () =>
                {
                    if (!File.Exists(full))
                    {
                        return; // Save As to a new file: there is no previous state to keep.
                    }

                    if (_identity.TryGetIdentity(full) is { } identity)
                    {
                        _pendingReplacements[VersionPaths.Key(full)] = identity;
                        if (_open.TryGetValue(document.Id, out var open))
                        {
                            open.AddIdentity(identity);
                        }
                    }

                    await _store.SnapshotAsync(new VersionSnapshotRequest(full, reason, VersionMark.None, SkipIfUnchanged: true, document.Kind), linked.Token).ConfigureAwait(false);
                },
                linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("The pre-save snapshot of {Path} did not finish within {Timeout}; saving without it.", full, _options.BeforeSaveTimeout);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The pre-save snapshot of {Path} failed; saving without it.", full);
        }

        ScheduleMaintenance();
    }

    /// <inheritdoc />
    public async Task OnAfterSaveAsync(PreviewDocument document, string path, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.Kind == DocumentKind.Scene3D || TryNormalize(path) is not { } full)
        {
            return;
        }

        if (_open.TryGetValue(document.Id, out var open))
        {
            open.AddPath(full);
        }

        if (_pendingReplacements.TryRemove(VersionPaths.Key(full), out var previous) && _store is IVersionChainRebinder rebinder)
        {
            await GuardAsync("chain re-keying after save", full, token => rebinder.RebindIdentityAsync(previous, full, token), ct).ConfigureAwait(false);
        }

        await GuardAsync(
            "Last Saved snapshot",
            full,
            token => _store.SnapshotAsync(new VersionSnapshotRequest(full, VersionReasons.Saved, VersionMark.LastSaved, SkipIfUnchanged: true, document.Kind), token),
            ct).ConfigureAwait(false);
        ScheduleMaintenance();
    }

    /// <inheritdoc />
    public async Task OnBeforeRestoreAsync(PreviewDocument document, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!IsTracked(document))
        {
            return;
        }

        await GuardAsync(
            "Before Restore snapshot",
            document.FilePath!,
            token => _store.SnapshotAsync(new VersionSnapshotRequest(document.FilePath!, VersionReasons.BeforeRestore, VersionMark.BeforeRestore, SkipIfUnchanged: true, document.Kind), token),
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Deletes the versions listed for <paramref name="path"/> (by path and by its current identity), for every path and file
    /// identity the document had in this session (an atomic save gives the file a new identity), and for the document's
    /// current path; then clears the document's Last Opened version so Revert To › Last Opened is no longer offered.
    /// Blobs whose last reference goes are deleted by the store. Runs on the thread pool; failures throw.
    /// </remarks>
    public async Task<int> PurgeHistoryAsync(PreviewDocument document, string path, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = TryNormalize(path) ?? throw new ArgumentException("The path is not valid.", nameof(path));
        _open.TryGetValue(document.Id, out var entry);
        _pendingReplacements.TryRemove(VersionPaths.Key(full), out var pending);
        var deleted = await Task.Run(
            async () =>
            {
                var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { full };
                var identities = new HashSet<FileIdentity>();
                if (entry is not null)
                {
                    paths.UnionWith(entry.Paths);
                    identities.UnionWith(entry.Identities);
                }

                if (TryNormalize(document.FilePath) is { } current)
                {
                    paths.Add(current);
                }

                if (pending is { } previous)
                {
                    identities.Add(previous);
                }

                var targets = new HashSet<VersionId>();
                foreach (var p in paths)
                {
                    foreach (var v in await _store.ListAsync(p, ct).ConfigureAwait(false))
                    {
                        targets.Add(v.Id);
                    }
                }

                foreach (var identity in identities)
                {
                    foreach (var v in await _store.ListByIdentityAsync(identity, ct).ConfigureAwait(false))
                    {
                        targets.Add(v.Id);
                    }
                }

                foreach (var id in targets)
                {
                    await _store.DeleteAsync(id, CancellationToken.None).ConfigureAwait(false);
                }

                return targets.Count;
            },
            ct).ConfigureAwait(false);
        if (entry is not null)
        {
            entry.LastOpened = null;
        }

        _logger.LogInformation("Version History of {Path} purged after content was permanently removed: {Count} version(s) deleted.", full, deleted);
        return deleted;
    }

    /// <inheritdoc />
    public async Task<int> DeleteAllHistoryAsync(CancellationToken ct = default)
    {
        _pendingReplacements.Clear();
        var deleted = await Task.Run(() => _store.DeleteAllAsync(ct), ct).ConfigureAwait(false);
        foreach (var entry in _open.Values)
        {
            entry.LastOpened = null;
        }

        _logger.LogInformation("Version History cleared from Settings: {Count} version(s) deleted.", deleted);
        return deleted;
    }

    /// <inheritdoc />
    public void OnDocumentClosed(PreviewDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        _open.TryRemove(document.Id, out _);
    }

    /// <inheritdoc />
    public IReadOnlyCollection<VersionId> GetProtectedVersions()
        => [.. _open.Values.Select(e => e.LastOpened).Where(v => v.HasValue).Select(v => v!.Value).Distinct()];

    /// <summary>
    /// Finds the version File › Revert To offers for a mark: this session's Last Opened version of the document, or the
    /// newest version of its file carrying <paramref name="mark"/>.
    /// </summary>
    /// <param name="document">The document.</param>
    /// <param name="mark">The mark (usually <see cref="VersionMark.LastOpened"/> or <see cref="VersionMark.LastSaved"/>).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The version, or <see langword="null"/> when there is none.</returns>
    public async Task<VersionInfo?> FindMarkedVersionAsync(PreviewDocument document, VersionMark mark, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!IsTracked(document) || mark == VersionMark.None)
        {
            return null;
        }

        if (mark == VersionMark.LastOpened && _open.TryGetValue(document.Id, out var entry) && entry.LastOpened is { } opened
            && await _store.GetAsync(opened, ct).ConfigureAwait(false) is { } info)
        {
            return info;
        }

        var versions = await _store.ListAsync(document.FilePath!, ct).ConfigureAwait(false);
        return versions.FirstOrDefault(v => v.Mark == mark);
    }

    /// <summary>Prunes the store now with the configured policy, protecting the Last Opened versions of open documents.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What was removed.</returns>
    public Task<PruneReport> RunMaintenanceAsync(CancellationToken ct = default) => _store.PruneAsync(_options.RetentionPolicy, GetProtectedVersions(), ct);

    /// <summary>Returns a task that completes when the background prune (if any) finished.</summary>
    /// <returns>The task (never faults).</returns>
    public Task WhenIdleAsync()
    {
        lock (_maintenanceSync)
        {
            return _maintenance;
        }
    }

    /// <summary>Stops scheduling prunes and waits for a running one.</summary>
    /// <returns>A task that completes when idle.</returns>
    public async ValueTask DisposeAsync()
    {
        lock (_maintenanceSync)
        {
            _disposed = true;
        }

        await WhenIdleAsync().ConfigureAwait(false);
    }

    private static string? TryNormalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            return VersionPaths.Normalize(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private async Task<T?> GuardAsync<T>(string what, string path, Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        try
        {
            return await Task.Run(() => work(ct), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Version tracking: the {What} of {Path} failed.", what, path);
            return default;
        }
    }

    private void ScheduleMaintenance()
    {
        lock (_maintenanceSync)
        {
            var now = _time.GetUtcNow();
            if (_disposed || !_maintenance.IsCompleted || (_lastPrune is { } last && now - last < _options.PruneInterval))
            {
                return;
            }

            _lastPrune = now;
            _maintenance = Task.Run(PruneInBackgroundAsync);
        }
    }

    private async Task PruneInBackgroundAsync()
    {
        try
        {
            await RunMaintenanceAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Version Store retention failed.");
        }
    }

    private sealed class OpenDocument
    {
        private readonly Lock _sync = new();
        private readonly List<string> _paths = [];
        private readonly List<FileIdentity> _identities = [];
        private long _lastOpened;

        public IReadOnlyList<string> Paths
        {
            get
            {
                lock (_sync)
                {
                    return [.. _paths];
                }
            }
        }

        public IReadOnlyList<FileIdentity> Identities
        {
            get
            {
                lock (_sync)
                {
                    return [.. _identities];
                }
            }
        }

        public VersionId? LastOpened
        {
            get => Volatile.Read(ref _lastOpened) is var v and not 0 ? new VersionId(v) : null;
            set => Volatile.Write(ref _lastOpened, value?.Value ?? 0);
        }

        public void AddPath(string path)
        {
            if (TryNormalize(path) is not { } full)
            {
                return;
            }

            lock (_sync)
            {
                if (!_paths.Contains(full, StringComparer.OrdinalIgnoreCase))
                {
                    _paths.Add(full);
                }
            }
        }

        public void AddIdentity(FileIdentity? identity)
        {
            if (identity is not { } id)
            {
                return;
            }

            lock (_sync)
            {
                if (!_identities.Contains(id))
                {
                    _identities.Add(id);
                }
            }
        }
    }
}
