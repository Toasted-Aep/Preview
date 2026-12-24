using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Versioning;
using PreviewClone.Versioning.Internal;

namespace PreviewClone.Versioning;

/// <summary>
/// Opt-in Auto-Save (M3-DESIGN §8). While <see cref="Enabled"/>, every change of an attached document's undo stack that leaves
/// it dirty (re)starts an <see cref="IdleDelay"/> timer (default 5 s, on the injected <see cref="TimeProvider"/>); when it
/// elapses and no command or transaction is running and no save is in progress, the document is flushed on the
/// synchronization context it was attached on (the UI thread). The app flushes on window deactivation and close with
/// <see cref="FlushAllAsync"/> / <see cref="FlushAsync"/>.
/// <para>
/// A flush checks <see cref="AutoSaveEligibility"/> (staged redactions, read-only, forked, no file, 3D → <see cref="AutoSaveOutcome.Blocked"/>,
/// and the app falls back to explicit save), then saves through the app's persistence service with the pre-save snapshot
/// reason <see cref="VersionReasons.AutoSave"/> (and the Last Saved snapshot afterwards). The persistence service keeps an
/// encrypted PDF's encryption, so it re-opens with its password. Flushes of one document are serialised with each other,
/// with manual saves through <see cref="VersioningPersistenceService"/> and with restores; a failed save leaves the document
/// dirty and is reported through <see cref="Flushed"/>. <see cref="AutoSaveTrigger.Manual"/> ("Save a Version") also stores
/// a <see cref="VersionMark.Manual"/> version.
/// </para>
/// </summary>
public sealed class AutoSaveCoordinator : IAutoSaveCoordinator, IDisposable
{
    private readonly IDocumentPersistenceService _persistence;
    private readonly IVersionTracker _tracker;
    private readonly IVersionStore? _store;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Lock _sync = new();
    private readonly Dictionary<PreviewDocument, Attachment> _attachments = new(ReferenceEqualityComparer.Instance);
    private bool _enabled;

    /// <summary>Initializes a new instance of the <see cref="AutoSaveCoordinator"/> class (disabled until <see cref="Enabled"/> is set).</summary>
    /// <param name="persistence">The persistence service (normally the <see cref="VersioningPersistenceService"/> decorator).</param>
    /// <param name="tracker">The version tracker, used when <paramref name="persistence"/> is not the decorator.</param>
    /// <param name="store">The Version Store for "Save a Version"; none when omitted.</param>
    /// <param name="timeProvider">The clock for the idle debounce; <see cref="TimeProvider.System"/> when omitted.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="idleDelay">The idle debounce; <see cref="DefaultIdleDelay"/> when omitted.</param>
    public AutoSaveCoordinator(
        IDocumentPersistenceService persistence,
        IVersionTracker? tracker = null,
        IVersionStore? store = null,
        TimeProvider? timeProvider = null,
        ILogger<AutoSaveCoordinator>? logger = null,
        TimeSpan? idleDelay = null)
    {
        _persistence = persistence ?? throw new ArgumentNullException(nameof(persistence));
        _tracker = tracker ?? NullVersionTracker.Instance;
        _store = store;
        _time = timeProvider ?? TimeProvider.System;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        IdleDelay = idleDelay ?? DefaultIdleDelay;
        if (IdleDelay <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(idleDelay), IdleDelay, "The idle delay must be positive.");
        }
    }

    /// <inheritdoc />
    public event EventHandler<AutoSaveEventArgs>? Flushed;

    /// <summary>Gets the default idle debounce (5 s).</summary>
    public static TimeSpan DefaultIdleDelay { get; } = TimeSpan.FromSeconds(5);

    /// <inheritdoc />
    /// <remarks>
    /// Turning it off cancels pending debounces; turning it on arms them for attached dirty documents. Explicit
    /// <see cref="FlushAsync"/> calls are honoured either way; timers and <see cref="FlushAllAsync"/> only run while enabled.
    /// </remarks>
    public bool Enabled
    {
        get
        {
            lock (_sync)
            {
                return _enabled;
            }
        }

        set
        {
            lock (_sync)
            {
                if (_enabled == value)
                {
                    return;
                }

                _enabled = value;
                foreach (var attachment in _attachments.Values)
                {
                    if (value && attachment.Document.IsDirty)
                    {
                        attachment.Arm(IdleDelay);
                    }
                    else
                    {
                        attachment.Disarm();
                    }
                }
            }
        }
    }

    /// <inheritdoc />
    public TimeSpan IdleDelay { get; }

    /// <inheritdoc />
    /// <remarks>Attaching an attached document returns its existing attachment. Call on the UI thread: idle flushes are posted to its synchronization context.</remarks>
    public IDisposable Attach(PreviewDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        ObjectDisposedException.ThrowIf(document.IsDisposed, document);
        lock (_sync)
        {
            if (_attachments.TryGetValue(document, out var existing))
            {
                return existing;
            }

            var attachment = new Attachment(this, document, SynchronizationContext.Current);
            _attachments.Add(document, attachment);
            document.UndoStack.StateChanged += attachment.OnStateChanged;
            if (_enabled && document.IsDirty)
            {
                attachment.Arm(IdleDelay);
            }

            return attachment;
        }
    }

    /// <inheritdoc />
    public bool IsAttached(PreviewDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        lock (_sync)
        {
            return _attachments.ContainsKey(document);
        }
    }

    /// <inheritdoc />
    /// <remarks>Never throws except <see cref="OperationCanceledException"/> for <paramref name="ct"/>; failures are reported as <see cref="AutoSaveOutcome.Failed"/>.</remarks>
    public async Task<AutoSaveResult> FlushAsync(PreviewDocument document, AutoSaveTrigger trigger, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        lock (_sync)
        {
            if (_attachments.TryGetValue(document, out var attachment))
            {
                attachment.Disarm();
            }
        }

        AutoSaveResult result;
        var block = AutoSaveEligibility.Evaluate(document);
        if (block != AutoSaveBlockReason.None)
        {
            result = Blocked(document, block);
        }
        else
        {
            using (await DocumentSaveGate.EnterAsync(document, ct).ConfigureAwait(true))
            {
                // Re-evaluate: a manual save or restore may have run while waiting.
                block = AutoSaveEligibility.Evaluate(document);
                if (block != AutoSaveBlockReason.None)
                {
                    result = Blocked(document, block);
                }
                else if (!document.IsDirty)
                {
                    result = new AutoSaveResult(AutoSaveOutcome.NotDirty);
                }
                else
                {
                    result = await SaveAsync(document, ct).ConfigureAwait(true);
                }

                if (trigger == AutoSaveTrigger.Manual && result.Outcome is AutoSaveOutcome.Saved or AutoSaveOutcome.NotDirty)
                {
                    await SaveManualVersionAsync(document, ct).ConfigureAwait(true);
                }
            }
        }

        Flushed?.Invoke(this, new AutoSaveEventArgs(document, trigger, result));
        return result;
    }

    /// <inheritdoc />
    public async Task FlushAllAsync(AutoSaveTrigger trigger, CancellationToken ct = default)
    {
        PreviewDocument[] dirty;
        lock (_sync)
        {
            if (!_enabled)
            {
                return;
            }

            dirty = [.. _attachments.Keys.Where(d => !d.IsDisposed && d.IsDirty)];
        }

        await Task.WhenAll(dirty.Select(d => FlushAsync(d, trigger, ct))).ConfigureAwait(true);
    }

    /// <summary>Detaches every document and stops all timers.</summary>
    public void Dispose()
    {
        Attachment[] all;
        lock (_sync)
        {
            all = [.. _attachments.Values];
        }

        foreach (var attachment in all)
        {
            attachment.Dispose();
        }
    }

    private AutoSaveResult Blocked(PreviewDocument document, AutoSaveBlockReason block)
    {
        if (block == AutoSaveBlockReason.Disposed)
        {
            Detach(document);
        }

        return new AutoSaveResult(AutoSaveOutcome.Blocked, block);
    }

    private async Task<AutoSaveResult> SaveAsync(PreviewDocument document, CancellationToken ct)
    {
        try
        {
            if (_persistence is VersioningPersistenceService versioning)
            {
                await versioning.SaveDocumentCoreAsync(document, VersionReasons.AutoSave, ct).ConfigureAwait(true);
            }
            else
            {
                await _tracker.OnBeforeSaveAsync(document, document.FilePath!, VersionReasons.AutoSave, ct).ConfigureAwait(true);
                var saved = await _persistence.SaveDocumentAsync(document, ct).ConfigureAwait(true);
                if (saved.Written && !string.IsNullOrEmpty(saved.Path))
                {
                    await _tracker.OnAfterSaveAsync(document, saved.Path, CancellationToken.None).ConfigureAwait(true);
                }
            }

            return new AutoSaveResult(AutoSaveOutcome.Saved);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Auto-Save of {Document} failed; it stays dirty.", document.DisplayName);
            return new AutoSaveResult(AutoSaveOutcome.Failed, Error: ex);
        }
    }

    private async Task SaveManualVersionAsync(PreviewDocument document, CancellationToken ct)
    {
        if (_store is null || string.IsNullOrEmpty(document.FilePath))
        {
            return;
        }

        var request = new VersionSnapshotRequest(document.FilePath, VersionReasons.Manual, VersionMark.Manual, SkipIfUnchanged: true, document.Kind);
        try
        {
            await Task.Run(() => _store.SnapshotAsync(request, ct), ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not store the manual version of {Document}.", document.DisplayName);
        }
    }

    private void OnDocumentChanged(Attachment attachment)
    {
        lock (_sync)
        {
            if (!_enabled || !_attachments.TryGetValue(attachment.Document, out var current) || !ReferenceEquals(current, attachment))
            {
                return;
            }

            if (attachment.Document.IsDirty)
            {
                attachment.Arm(IdleDelay);
            }
            else
            {
                attachment.Disarm();
            }
        }
    }

    private void OnIdle(Attachment attachment)
    {
        var document = attachment.Document;
        lock (_sync)
        {
            if (!_enabled || !_attachments.TryGetValue(document, out var current) || !ReferenceEquals(current, attachment))
            {
                return;
            }

            if (document.IsDisposed)
            {
                DetachLocked(attachment);
                return;
            }

            if (!document.IsDirty)
            {
                return;
            }

            if (document.UndoStack.IsBusy || document.UndoStack.IsInTransaction || DocumentSaveGate.IsBusy(document))
            {
                attachment.Arm(IdleDelay); // An edit or save is still running: try again after another idle period.
                return;
            }
        }

        if (attachment.Context is { } context)
        {
            context.Post(static state => _ = ((Attachment)state!).Owner.RunIdleFlushAsync((Attachment)state), attachment);
        }
        else
        {
            _ = RunIdleFlushAsync(attachment);
        }
    }

    private async Task RunIdleFlushAsync(Attachment attachment)
    {
        try
        {
            await FlushAsync(attachment.Document, AutoSaveTrigger.Idle).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Idle Auto-Save of {Document} failed.", attachment.Document.DisplayName);
        }
    }

    private void Detach(PreviewDocument document)
    {
        lock (_sync)
        {
            if (_attachments.TryGetValue(document, out var attachment))
            {
                DetachLocked(attachment);
            }
        }
    }

    private void DetachLocked(Attachment attachment)
    {
        if (_attachments.TryGetValue(attachment.Document, out var current) && ReferenceEquals(current, attachment))
        {
            _attachments.Remove(attachment.Document);
        }

        attachment.Document.UndoStack.StateChanged -= attachment.OnStateChanged;
        attachment.DisposeTimer();
    }

    private sealed class Attachment(AutoSaveCoordinator owner, PreviewDocument document, SynchronizationContext? context) : IDisposable
    {
        private ITimer? _timer;

        public AutoSaveCoordinator Owner { get; } = owner;

        public PreviewDocument Document { get; } = document;

        public SynchronizationContext? Context { get; } = context;

        public void OnStateChanged(object? sender, EventArgs e) => Owner.OnDocumentChanged(this);

        // Called under the owner's lock.
        public void Arm(TimeSpan delay)
        {
            _timer ??= Owner._time.CreateTimer(static state => ((Attachment)state!).Owner.OnIdle((Attachment)state), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _timer.Change(delay, Timeout.InfiniteTimeSpan);
        }

        // Called under the owner's lock.
        public void Disarm() => _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        // Called under the owner's lock.
        public void DisposeTimer()
        {
            _timer?.Dispose();
            _timer = null;
        }

        public void Dispose()
        {
            lock (Owner._sync)
            {
                Owner.DetachLocked(this);
            }
        }
    }
}
