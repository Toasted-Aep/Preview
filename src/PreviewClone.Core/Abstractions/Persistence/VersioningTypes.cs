using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Abstractions.Persistence;

/// <summary>A distinguished version in a chain (File › Revert To).</summary>
public enum VersionMark
{
    /// <summary>No mark.</summary>
    None,

    /// <summary>The state when the document was first opened in this session (Revert To › Last Opened).</summary>
    LastOpened,

    /// <summary>The state after the last successful save (Revert To › Last Saved).</summary>
    LastSaved,

    /// <summary>The state saved just before a Restore replaced the file.</summary>
    BeforeRestore,

    /// <summary>A version the user saved explicitly ("Save a Version", Ctrl+S in Auto-Save mode).</summary>
    Manual,
}

/// <summary>The well-known <see cref="VersionInfo.Reason"/> values (shown in the Version History timeline).</summary>
public static class VersionReasons
{
    /// <summary>First open in a session.</summary>
    public const string Opened = "opened";

    /// <summary>The file's state immediately before a save overwrote it.</summary>
    public const string BeforeSave = "before-save";

    /// <summary>The file's state after a successful save.</summary>
    public const string Saved = "saved";

    /// <summary>The file's state before Restore replaced it.</summary>
    public const string BeforeRestore = "before-restore";

    /// <summary>An Auto-Save flush.</summary>
    public const string AutoSave = "auto-save";

    /// <summary>"Save a Version".</summary>
    public const string Manual = "manual";
}

/// <summary>A request for <see cref="IVersionStore.SnapshotAsync(VersionSnapshotRequest, CancellationToken)"/>.</summary>
/// <param name="Path">The file to snapshot.</param>
/// <param name="Reason">The reason (<see cref="VersionReasons"/>).</param>
/// <param name="Mark">The mark to set on the stored version.</param>
/// <param name="SkipIfUnchanged">Store nothing when the content equals the chain's newest version (Last Opened).</param>
/// <param name="Kind">The document kind, or <see langword="null"/>.</param>
/// <param name="Label">An optional label.</param>
public sealed record VersionSnapshotRequest(string Path, string Reason, VersionMark Mark = VersionMark.None, bool SkipIfUnchanged = false, DocumentKind? Kind = null, string? Label = null)
{
    /// <summary>Gets the path (validated non-blank).</summary>
    public string Path { get; init; } = !string.IsNullOrWhiteSpace(Path) ? Path : throw new ArgumentException("A snapshot needs a path.", nameof(Path));

    /// <summary>Gets the reason (validated non-blank).</summary>
    public string Reason { get; init; } = !string.IsNullOrWhiteSpace(Reason) ? Reason : throw new ArgumentException("A snapshot needs a reason.", nameof(Reason));
}

/// <summary>
/// Which versions survive pruning (M3-DESIGN §8). Ages are absolute: keep every version younger than
/// <see cref="KeepAllFor"/>, one per hour up to <see cref="HourlyFor"/>, one per day up to <see cref="DailyFor"/>, one per
/// week up to <see cref="WeeklyFor"/>, nothing older; then the byte caps prune oldest first.
/// </summary>
/// <param name="KeepAllFor">Keep everything younger than this (default 24 h).</param>
/// <param name="HourlyFor">Hourly thinning up to this age (default 7 days).</param>
/// <param name="DailyFor">Daily thinning up to this age (default 30 days).</param>
/// <param name="WeeklyFor">Weekly thinning up to this age (default 365 days).</param>
/// <param name="MaxBytesPerFile">The stored-bytes cap per file chain (default 512 MB).</param>
/// <param name="MaxBytesTotal">The stored-bytes cap for the whole store (default 4 GB).</param>
public sealed record RetentionPolicy(TimeSpan KeepAllFor, TimeSpan HourlyFor, TimeSpan DailyFor, TimeSpan WeeklyFor, long MaxBytesPerFile, long MaxBytesTotal)
{
    /// <summary>Gets the default policy: 24 h / 7 d / 30 d / 1 y / 512 MB / 4 GB.</summary>
    public static RetentionPolicy Default { get; } = new(
        TimeSpan.FromHours(24), TimeSpan.FromDays(7), TimeSpan.FromDays(30), TimeSpan.FromDays(365), 512L * 1024 * 1024, 4L * 1024 * 1024 * 1024);

    /// <summary>Gets the keep-all age (validated non-negative).</summary>
    public TimeSpan KeepAllFor { get; init; } = KeepAllFor >= TimeSpan.Zero ? KeepAllFor : throw new ArgumentOutOfRangeException(nameof(KeepAllFor), KeepAllFor, "Ages must not be negative.");

    /// <summary>Gets the hourly age (validated ≥ <see cref="KeepAllFor"/>).</summary>
    public TimeSpan HourlyFor { get; init; } = HourlyFor >= KeepAllFor ? HourlyFor : throw new ArgumentOutOfRangeException(nameof(HourlyFor), HourlyFor, "Tier ages must not decrease.");

    /// <summary>Gets the daily age (validated ≥ <see cref="HourlyFor"/>).</summary>
    public TimeSpan DailyFor { get; init; } = DailyFor >= HourlyFor ? DailyFor : throw new ArgumentOutOfRangeException(nameof(DailyFor), DailyFor, "Tier ages must not decrease.");

    /// <summary>Gets the weekly age (validated ≥ <see cref="DailyFor"/>).</summary>
    public TimeSpan WeeklyFor { get; init; } = WeeklyFor >= DailyFor ? WeeklyFor : throw new ArgumentOutOfRangeException(nameof(WeeklyFor), WeeklyFor, "Tier ages must not decrease.");

    /// <summary>Gets the per-file cap (validated positive; <see cref="long.MaxValue"/> = unlimited).</summary>
    public long MaxBytesPerFile { get; init; } = MaxBytesPerFile > 0 ? MaxBytesPerFile : throw new ArgumentOutOfRangeException(nameof(MaxBytesPerFile), MaxBytesPerFile, "Byte caps must be positive.");

    /// <summary>Gets the total cap (validated positive; <see cref="long.MaxValue"/> = unlimited).</summary>
    public long MaxBytesTotal { get; init; } = MaxBytesTotal > 0 ? MaxBytesTotal : throw new ArgumentOutOfRangeException(nameof(MaxBytesTotal), MaxBytesTotal, "Byte caps must be positive.");
}

/// <summary>What <see cref="IVersionStore.PruneAsync(RetentionPolicy, IReadOnlyCollection{VersionId}, CancellationToken)"/> removed.</summary>
/// <param name="Removed">The removed versions.</param>
/// <param name="BlobsRemoved">Blobs deleted because no version referenced them any more.</param>
/// <param name="BytesFreed">Stored bytes freed on disk.</param>
public sealed record PruneReport(IReadOnlyList<VersionId> Removed, int BlobsRemoved, long BytesFreed)
{
    /// <summary>Gets an empty report.</summary>
    public static PruneReport Empty { get; } = new([], 0, 0);

    /// <summary>Gets the number of removed versions.</summary>
    public int VersionsRemoved => Removed.Count;
}

/// <summary>Store-wide statistics (Settings › General storage line).</summary>
/// <param name="FileCount">Tracked file chains.</param>
/// <param name="VersionCount">Stored versions.</param>
/// <param name="BlobCount">Distinct blobs.</param>
/// <param name="OriginalBytes">Sum of the original sizes of all versions.</param>
/// <param name="StoredBytes">Bytes the blobs occupy on disk.</param>
public sealed record VersionStoreStats(int FileCount, int VersionCount, int BlobCount, long OriginalBytes, long StoredBytes);

/// <summary>
/// The version-tracking hook called by the persistence path and the App (M3-DESIGN §8 "When snapshots are taken").
/// Implementations snapshot off the UI thread and <b>never throw</b> except <see cref="OperationCanceledException"/>:
/// failures are logged and must not block opening or saving.
/// </summary>
public interface IVersionTracker
{
    /// <summary>The document was opened: store a Last Opened version when the content differs from the newest version.</summary>
    /// <param name="document">The document (with its file path).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when tracked.</returns>
    Task OnDocumentOpenedAsync(PreviewDocument document, CancellationToken ct = default);

    /// <summary>A save is about to overwrite <paramref name="targetPath"/>: store the file's current (pre-save) state.</summary>
    /// <param name="document">The document.</param>
    /// <param name="targetPath">The file about to be written.</param>
    /// <param name="reason">The reason (<see cref="VersionReasons.BeforeSave"/> or <see cref="VersionReasons.AutoSave"/>).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when tracked.</returns>
    Task OnBeforeSaveAsync(PreviewDocument document, string targetPath, string reason = VersionReasons.BeforeSave, CancellationToken ct = default);

    /// <summary>A save succeeded: store the new state as Last Saved.</summary>
    /// <param name="document">The document.</param>
    /// <param name="path">The written file.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when tracked.</returns>
    Task OnAfterSaveAsync(PreviewDocument document, string path, CancellationToken ct = default);

    /// <summary>A Restore is about to replace the file: store its current state as Before Restore.</summary>
    /// <param name="document">The document.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when tracked.</returns>
    Task OnBeforeRestoreAsync(PreviewDocument document, CancellationToken ct = default);

    /// <summary>The document was closed: its Last Opened version is no longer protected from pruning.</summary>
    /// <param name="document">The document.</param>
    void OnDocumentClosed(PreviewDocument document);

    /// <summary>Returns the versions currently protected from pruning (Last Opened of open documents).</summary>
    /// <returns>The versions.</returns>
    IReadOnlyCollection<VersionId> GetProtectedVersions();

    /// <summary>
    /// Content was permanently removed from <paramref name="path"/> (Redact and Save, or the file was re-written with a
    /// password): deletes every stored version of the file's chain(s) — so neither File › Revert To nor the Version History
    /// browser can bring the removed content back — and forgets the document's Last Opened version. Unlike the other hooks
    /// this one reports failure, because silently keeping the old content would break the "cannot be recovered" promise.
    /// </summary>
    /// <param name="document">The document that was saved.</param>
    /// <param name="path">The file that now holds the redacted (or encrypted) content.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The number of versions deleted.</returns>
    /// <exception cref="IOException">The store could not delete the versions.</exception>
    Task<int> PurgeHistoryAsync(PreviewDocument document, string path, CancellationToken ct = default);

    /// <summary>
    /// Deletes the whole Version Store (Settings › Delete All Versions) and forgets the Last Opened version of every open
    /// document. Failures throw.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The number of versions deleted.</returns>
    /// <exception cref="IOException">The store could not delete the versions.</exception>
    Task<int> DeleteAllHistoryAsync(CancellationToken ct = default);
}

/// <summary>The tracker used when no Version Store is registered: every hook is a no-op.</summary>
public sealed class NullVersionTracker : IVersionTracker
{
    /// <summary>Gets a shared instance.</summary>
    public static NullVersionTracker Instance { get; } = new();

    /// <inheritdoc />
    public Task OnDocumentOpenedAsync(PreviewDocument document, CancellationToken ct = default) => Task.CompletedTask;

    /// <inheritdoc />
    public Task OnBeforeSaveAsync(PreviewDocument document, string targetPath, string reason = VersionReasons.BeforeSave, CancellationToken ct = default) => Task.CompletedTask;

    /// <inheritdoc />
    public Task OnAfterSaveAsync(PreviewDocument document, string path, CancellationToken ct = default) => Task.CompletedTask;

    /// <inheritdoc />
    public Task OnBeforeRestoreAsync(PreviewDocument document, CancellationToken ct = default) => Task.CompletedTask;

    /// <inheritdoc />
    public void OnDocumentClosed(PreviewDocument document)
    {
    }

    /// <inheritdoc />
    public IReadOnlyCollection<VersionId> GetProtectedVersions() => [];

    /// <inheritdoc />
    public Task<int> PurgeHistoryAsync(PreviewDocument document, string path, CancellationToken ct = default) => Task.FromResult(0);

    /// <inheritdoc />
    public Task<int> DeleteAllHistoryAsync(CancellationToken ct = default) => Task.FromResult(0);
}

/// <summary>What triggered an Auto-Save flush.</summary>
public enum AutoSaveTrigger
{
    /// <summary>The idle debounce elapsed (5 s after the last edit).</summary>
    Idle,

    /// <summary>The window was deactivated.</summary>
    Deactivated,

    /// <summary>The document or window is closing (no "Save changes?" prompt in Auto-Save mode).</summary>
    Closing,

    /// <summary>The user asked ("Save a Version" / Ctrl+S).</summary>
    Manual,
}

/// <summary>Why a document cannot be auto-saved.</summary>
public enum AutoSaveBlockReason
{
    /// <summary>Not blocked.</summary>
    None,

    /// <summary>The document has no file yet (needs Save As).</summary>
    NoFile,

    /// <summary>The document is read-only.</summary>
    ReadOnly,

    /// <summary>The PDF has staged redactions (they require the explicit permanent-redaction confirmation).</summary>
    StagedRedactions,

    /// <summary>The document is a forked copy (copy-on-edit) and needs Save As.</summary>
    ForkedCopy,

    /// <summary>The kind is not supported (3D documents other than single-file USD edited in place, Milestone 4).</summary>
    UnsupportedKind,

    /// <summary>The document was disposed.</summary>
    Disposed,
}

/// <summary>The outcome of one Auto-Save flush.</summary>
public enum AutoSaveOutcome
{
    /// <summary>Saved (pre-save snapshot taken first).</summary>
    Saved,

    /// <summary>Nothing to save.</summary>
    NotDirty,

    /// <summary>Not saved because of <see cref="AutoSaveResult.BlockReason"/> (falls back to explicit save).</summary>
    Blocked,

    /// <summary>The save failed (see <see cref="AutoSaveResult.Error"/>); the document stays dirty.</summary>
    Failed,
}

/// <summary>The result of an Auto-Save flush.</summary>
/// <param name="Outcome">The outcome.</param>
/// <param name="BlockReason">Why it was blocked, or <see cref="AutoSaveBlockReason.None"/>.</param>
/// <param name="Error">The failure, or <see langword="null"/>.</param>
public sealed record AutoSaveResult(AutoSaveOutcome Outcome, AutoSaveBlockReason BlockReason = AutoSaveBlockReason.None, Exception? Error = null);

/// <summary>Event data for <see cref="IAutoSaveCoordinator.Flushed"/>.</summary>
/// <param name="document">The document.</param>
/// <param name="trigger">The trigger.</param>
/// <param name="result">The result.</param>
public sealed class AutoSaveEventArgs(PreviewDocument document, AutoSaveTrigger trigger, AutoSaveResult result) : EventArgs
{
    /// <summary>Gets the document.</summary>
    public PreviewDocument Document { get; } = document;

    /// <summary>Gets the trigger.</summary>
    public AutoSaveTrigger Trigger { get; } = trigger;

    /// <summary>Gets the result.</summary>
    public AutoSaveResult Result { get; } = result;
}

/// <summary>
/// Opt-in Auto-Save (M3-DESIGN §8, <see cref="PersistenceMode.AutoSaveWithLocalSnapshots"/>): attached documents save
/// silently <see cref="IdleDelay"/> after the last edit (debounced on the undo stack's changes), on window deactivation
/// and on close; each flush is preceded by the pre-save snapshot (<see cref="IVersionTracker.OnBeforeSaveAsync"/>).
/// Documents blocked by <c>AutoSaveEligibility</c> (staged redactions, read-only, no file) fall back to explicit save.
/// </summary>
public interface IAutoSaveCoordinator
{
    /// <summary>Raised (on any thread) after each flush attempt.</summary>
    event EventHandler<AutoSaveEventArgs>? Flushed;

    /// <summary>Gets or sets a value indicating whether Auto-Save runs (mirrors the Default Save Behaviour preference).</summary>
    bool Enabled { get; set; }

    /// <summary>Gets the idle debounce (default 5 s).</summary>
    TimeSpan IdleDelay { get; }

    /// <summary>Starts watching a document; dispose the result (or close the document) to stop.</summary>
    /// <param name="document">The document.</param>
    /// <returns>The attachment.</returns>
    IDisposable Attach(PreviewDocument document);

    /// <summary>Returns whether a document is attached.</summary>
    /// <param name="document">The document.</param>
    /// <returns><see langword="true"/> when attached.</returns>
    bool IsAttached(PreviewDocument document);

    /// <summary>Flushes one document now (cancels its pending debounce).</summary>
    /// <param name="document">The document.</param>
    /// <param name="trigger">The trigger.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The result.</returns>
    Task<AutoSaveResult> FlushAsync(PreviewDocument document, AutoSaveTrigger trigger, CancellationToken ct = default);

    /// <summary>Flushes every attached dirty document (window deactivation, app exit).</summary>
    /// <param name="trigger">The trigger.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when all flushes finished.</returns>
    Task FlushAllAsync(AutoSaveTrigger trigger, CancellationToken ct = default);
}
