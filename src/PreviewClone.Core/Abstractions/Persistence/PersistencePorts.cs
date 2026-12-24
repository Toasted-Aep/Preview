using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Abstractions.Persistence;

/// <summary>Saves documents back to their files (direct-on-file workflow).</summary>
public interface IDocumentPersistenceService
{
    /// <summary>Saves the document to its file and marks its undo stack saved.</summary>
    /// <param name="document">The document.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when the file is written.</returns>
    Task SaveAsync(PreviewDocument document, CancellationToken ct);

    /// <summary>Saves the document to a new file, which becomes its file.</summary>
    /// <param name="document">The document.</param>
    /// <param name="path">The new file.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when the file is written.</returns>
    Task SaveAsAsync(PreviewDocument document, string path, CancellationToken ct);

    /// <summary>Discards unsaved changes by reloading the document from its file.</summary>
    /// <param name="document">The document.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when the document is reloaded.</returns>
    Task RevertAsync(PreviewDocument document, CancellationToken ct);

    /// <summary>
    /// Saves the document to its file like <see cref="SaveAsync"/> and reports the outcome (M2: permanent redaction applied,
    /// document reloaded, HDR kept). The default implementation calls <see cref="SaveAsync"/> and reports a plain write of
    /// <see cref="PreviewDocument.FilePath"/>.
    /// </summary>
    /// <param name="document">The document.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The outcome.</returns>
    async Task<DocumentSaveResult> SaveDocumentAsync(PreviewDocument document, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(document);
        await SaveAsync(document, ct).ConfigureAwait(true);
        return new DocumentSaveResult(document.FilePath ?? string.Empty, Written: true);
    }

    /// <summary>
    /// Saves the document to a new file like <see cref="SaveAsAsync"/> and reports the outcome (M2). The default
    /// implementation calls <see cref="SaveAsAsync"/> and reports a plain write of <paramref name="path"/>.
    /// </summary>
    /// <param name="document">The document.</param>
    /// <param name="path">The new file.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The outcome.</returns>
    async Task<DocumentSaveResult> SaveDocumentAsAsync(PreviewDocument document, string path, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(document);
        await SaveAsAsync(document, path, ct).ConfigureAwait(true);
        return new DocumentSaveResult(path, Written: true);
    }
}

/// <summary>Identifies a stored snapshot (Milestone 3).</summary>
/// <param name="Value">The store's identifier.</param>
public readonly record struct VersionId(long Value);

/// <summary>A stored snapshot (Milestone 3).</summary>
/// <param name="Id">The snapshot identifier.</param>
/// <param name="Path">The file path the snapshot belongs to (the path at snapshot time).</param>
/// <param name="CreatedAt">When the snapshot was taken.</param>
/// <param name="Reason">Why it was taken (see <see cref="VersionReasons"/>).</param>
/// <param name="SizeBytes">The original content size.</param>
/// <param name="ContentHash">The content-address (lower-case hex SHA-256) of the snapshot blob.</param>
public sealed record VersionInfo(VersionId Id, string Path, DateTimeOffset CreatedAt, string Reason, long SizeBytes, string ContentHash)
{
    /// <summary>Gets the file identity the version chain is keyed by, or <see langword="null"/> when unknown.</summary>
    public FileIdentity? Identity { get; init; }

    /// <summary>Gets the mark (Last Opened / Last Saved / Before Restore / Manual), or <see cref="VersionMark.None"/>.</summary>
    public VersionMark Mark { get; init; }

    /// <summary>Gets the compressed size on disk of the version's blob (shared blobs are counted for every version).</summary>
    public long StoredBytes { get; init; }

    /// <summary>Gets the document kind, or <see langword="null"/> when unknown.</summary>
    public DocumentKind? DocumentKind { get; init; }

    /// <summary>Gets an optional user label ("Save a Version" name), or <see langword="null"/>.</summary>
    public string? Label { get; init; }
}

/// <summary>
/// Local snapshot store keyed by path and NTFS File ID (Milestone 3, M3-DESIGN §8): SQLite index (WAL, transactions) +
/// content-addressed Brotli blobs (dedup, refcounted, fsynced before the row; orphan sweep on start).
/// </summary>
public interface IVersionStore
{
    /// <summary>Stores a snapshot of a file.</summary>
    /// <param name="path">The file.</param>
    /// <param name="reason">Why the snapshot is taken.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The snapshot identifier.</returns>
    Task<VersionId> SnapshotAsync(string path, string reason, CancellationToken ct = default);

    /// <summary>Lists the snapshots of a file, newest first.</summary>
    /// <param name="path">The file.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The snapshots.</returns>
    Task<IReadOnlyList<VersionInfo>> ListAsync(string path, CancellationToken ct = default);

    /// <summary>Restores a snapshot to a file.</summary>
    /// <param name="id">The snapshot.</param>
    /// <param name="targetPath">The file to write.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when the file is written.</returns>
    Task RestoreAsync(VersionId id, string targetPath, CancellationToken ct = default);

    /// <summary>
    /// Stores a snapshot with a mark and kind (M3). With <see cref="VersionSnapshotRequest.SkipIfUnchanged"/> nothing is stored
    /// when the content equals the chain's newest version (the newest version is then marked instead).
    /// </summary>
    /// <param name="request">The request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The stored (or re-marked newest) version, or <see langword="null"/> when the file does not exist.</returns>
    Task<VersionInfo?> SnapshotAsync(VersionSnapshotRequest request, CancellationToken ct = default);

    /// <summary>Returns one version, or <see langword="null"/>.</summary>
    /// <param name="id">The version.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The version.</returns>
    Task<VersionInfo?> GetAsync(VersionId id, CancellationToken ct = default);

    /// <summary>Opens the (decompressed) content of a version for reading.</summary>
    /// <param name="id">The version.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A readable stream the caller disposes.</returns>
    /// <exception cref="KeyNotFoundException">No such version.</exception>
    Task<Stream> OpenReadAsync(VersionId id, CancellationToken ct = default);

    /// <summary>Deletes a version (its blob is removed when no longer referenced).</summary>
    /// <param name="id">The version.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when deleted.</returns>
    Task DeleteAsync(VersionId id, CancellationToken ct = default);

    /// <summary>
    /// Prunes versions with <c>RetentionPlanner</c>, never removing <paramref name="protectedVersions"/>; a chain's newest
    /// version survives while its file exists, unless the store-wide byte cap cannot be met otherwise.
    /// </summary>
    /// <param name="policy">The policy.</param>
    /// <param name="protectedVersions">Versions that must survive (Last Opened of open documents).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What was removed.</returns>
    Task<PruneReport> PruneAsync(RetentionPolicy policy, IReadOnlyCollection<VersionId> protectedVersions, CancellationToken ct = default);

    /// <summary>Deletes every version of every file and the blobs they used (Settings › Delete All Versions).</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The number of versions deleted.</returns>
    Task<int> DeleteAllAsync(CancellationToken ct = default);

    /// <summary>Prunes versions with no extra protected versions.</summary>
    /// <param name="policy">The policy.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What was removed.</returns>
    Task<PruneReport> PruneAsync(RetentionPolicy policy, CancellationToken ct = default) => PruneAsync(policy, [], ct);

    /// <summary>Returns store-wide statistics.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The statistics.</returns>
    Task<VersionStoreStats> StatsAsync(CancellationToken ct = default);

    /// <summary>Lists the versions of a file identity (follows renames/moves on the same volume), newest first.</summary>
    /// <param name="identity">The identity.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The versions.</returns>
    Task<IReadOnlyList<VersionInfo>> ListByIdentityAsync(FileIdentity identity, CancellationToken ct = default);

    /// <summary>Sets the mark of a version (a chain holds at most one Last Opened and one Last Saved: the previous holder is cleared).</summary>
    /// <param name="id">The version.</param>
    /// <param name="mark">The mark.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when stored.</returns>
    Task MarkAsync(VersionId id, VersionMark mark, CancellationToken ct = default);
}

/// <summary>A stable file identity (volume serial number + NTFS file ID) that survives renames and moves.</summary>
/// <param name="VolumeSerialNumber">The volume serial number.</param>
/// <param name="FileId">The 128-bit file identifier.</param>
public readonly record struct FileIdentity(ulong VolumeSerialNumber, UInt128 FileId)
{
    /// <summary>
    /// Gets a value indicating whether the identity is derived from the path (non-NTFS or network volumes, M3-DESIGN §8):
    /// such chains do not follow renames.
    /// </summary>
    public bool IsPathKeyed { get; init; }

    /// <summary>
    /// Creates a deterministic path-keyed identity: volume 0 and the first 128 bits of SHA-256 over the full path
    /// (upper-cased invariant, forward slashes as backslashes, trailing separators trimmed), flagged <see cref="IsPathKeyed"/>.
    /// </summary>
    /// <param name="fullPath">The full path.</param>
    /// <returns>The identity.</returns>
    public static FileIdentity FromPath(string fullPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fullPath);
        var normalized = fullPath.Replace('/', '\\').TrimEnd('\\').ToUpperInvariant();
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(normalized));
        var hi = System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(hash);
        var lo = System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(hash.AsSpan(8));
        return new FileIdentity(0, new UInt128(hi, lo)) { IsPathKeyed = true };
    }
}

/// <summary>
/// Looks up NTFS file identities (Milestone 3): <c>GetFileInformationByHandleEx(FileIdInfo)</c> (128-bit) with a
/// <c>GetFileInformationByHandle</c> (64-bit) fallback; non-NTFS/network files get <see cref="FileIdentity.FromPath"/>.
/// </summary>
public interface IFileIdentityService
{
    /// <summary>Returns the identity of a file, or <see langword="null"/> when it cannot be determined.</summary>
    /// <param name="path">The file.</param>
    /// <returns>The identity.</returns>
    FileIdentity? TryGetIdentity(string path);
}
