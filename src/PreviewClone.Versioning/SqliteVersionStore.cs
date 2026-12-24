using System.Buffers;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Versioning;
using PreviewClone.Versioning.Internal;

namespace PreviewClone.Versioning;

/// <summary>
/// The local Version Store (M3-DESIGN §8): <c>versions.db</c> (Microsoft.Data.Sqlite, WAL, <c>user_version</c> migrations) indexes
/// content-addressed Brotli blobs under <c>blobs\ab\cd\&lt;sha256&gt;.br</c> (deduplicated, reference-counted).
/// <para>
/// <b>Chains.</b> A chain (<c>files</c> row) is keyed by <see cref="FileIdentity"/> from <see cref="IFileIdentityService"/>, so a
/// snapshot after a rename or move on the same volume continues the chain (and records the new path). A file replaced by
/// another program has a new identity and starts a new chain; <see cref="ListAsync"/> still lists the old chain by path. The
/// app's own atomic saves re-key the chain through <see cref="IVersionChainRebinder"/>.
/// </para>
/// <para>
/// <b>Durability.</b> A snapshot streams the file once (SHA-256 + Brotli) into a staging file that is flushed to disk before it
/// is renamed into place, all before the version row is inserted; every write runs in an immediate transaction. On start the
/// store sweeps staging leftovers and blob files without a row (older than <see cref="VersionStoreOptions.OrphanGracePeriod"/>),
/// reconciles reference counts, and drops versions whose blob vanished. Restores are verified against the recorded hash before
/// the target is replaced atomically.
/// </para>
/// <para>
/// <b>Marks.</b> A version carries one <see cref="VersionMark"/>; a chain has at most one Last Opened and one Last Saved. A
/// skip-if-unchanged snapshot whose content equals the chain's newest version re-marks that version when it is unmarked
/// (or already carries the mark) and otherwise stores a row that shares the blob, so no existing mark is lost.
/// </para>
/// All database work is serialised on one connection and runs on the thread pool.
/// </summary>
public sealed class SqliteVersionStore : IVersionStore, IVersionChainRebinder, IDisposable, IAsyncDisposable
{
    /// <summary>The schema version this build writes (<c>PRAGMA user_version</c>).</summary>
    public const int SchemaVersion = 1;

    /// <summary>The database file name inside <see cref="RootDirectory"/>.</summary>
    public const string DatabaseFileName = "versions.db";

    private const string BlobExtension = ".br";
    private const int BufferSize = 1 << 16;

    private const string SelectVersion =
        "SELECT v.id, v.path, v.created_utc, v.reason, v.size, v.hash, v.mark, v.stored, v.label, " +
        "f.volume, f.file_id_hi, f.file_id_lo, f.path_keyed, f.kind FROM versions v JOIN files f ON f.id = v.file_id";

    private const string NewestFirst = " ORDER BY v.created_utc DESC, v.id DESC";

    private static readonly string[] Migrations =
    [
        """
        CREATE TABLE files(
            id INTEGER PRIMARY KEY,
            volume INTEGER NOT NULL,
            file_id_hi INTEGER NOT NULL,
            file_id_lo INTEGER NOT NULL,
            path TEXT NOT NULL,
            path_key TEXT NOT NULL,
            path_keyed INTEGER NOT NULL DEFAULT 0,
            kind INTEGER NULL,
            created INTEGER NOT NULL);
        CREATE UNIQUE INDEX ux_files_identity ON files(volume, file_id_hi, file_id_lo);
        CREATE INDEX ix_files_path ON files(path_key);
        CREATE TABLE blobs(
            hash TEXT NOT NULL PRIMARY KEY,
            size INTEGER NOT NULL,
            stored INTEGER NOT NULL,
            refs INTEGER NOT NULL) WITHOUT ROWID;
        CREATE TABLE versions(
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            file_id INTEGER NOT NULL REFERENCES files(id),
            created_utc INTEGER NOT NULL,
            reason TEXT NOT NULL,
            mark INTEGER NOT NULL DEFAULT 0,
            size INTEGER NOT NULL,
            stored INTEGER NOT NULL,
            hash TEXT NOT NULL REFERENCES blobs(hash),
            label TEXT NULL,
            path TEXT NOT NULL);
        CREATE INDEX ix_versions_file ON versions(file_id, created_utc);
        CREATE INDEX ix_versions_hash ON versions(hash);
        """,
    ];

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly VersionStoreOptions _options;
    private readonly IFileIdentityService _identity;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private SqliteConnection? _connection;
    private volatile bool _disposed;

    /// <summary>Initializes a new instance of the <see cref="SqliteVersionStore"/> class. Nothing touches the disk until first use.</summary>
    /// <param name="options">The options (root directory, limits); defaults when omitted.</param>
    /// <param name="identity">The file identity service; <see cref="NtfsFileIdentityService"/> when omitted.</param>
    /// <param name="timeProvider">The clock for version timestamps and retention; <see cref="TimeProvider.System"/> when omitted.</param>
    /// <param name="logger">The logger.</param>
    public SqliteVersionStore(VersionStoreOptions? options = null, IFileIdentityService? identity = null, TimeProvider? timeProvider = null, ILogger<SqliteVersionStore>? logger = null)
    {
        _options = options ?? new VersionStoreOptions();
        ArgumentException.ThrowIfNullOrWhiteSpace(_options.RootDirectory);
        if (_options.MaxSnapshotFileBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), _options.MaxSnapshotFileBytes, "MaxSnapshotFileBytes must be positive.");
        }

        _identity = identity ?? new NtfsFileIdentityService();
        _time = timeProvider ?? TimeProvider.System;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        RootDirectory = Path.GetFullPath(_options.RootDirectory);
    }

    /// <summary>Gets the store root.</summary>
    public string RootDirectory { get; }

    /// <summary>Gets the database path.</summary>
    public string DatabasePath => Path.Combine(RootDirectory, DatabaseFileName);

    /// <summary>Gets the blob directory.</summary>
    public string BlobDirectory => Path.Combine(RootDirectory, "blobs");

    private string StagingDirectory => Path.Combine(RootDirectory, "staging");

    /// <summary>Returns the path of a blob (<c>blobs\ab\cd\&lt;hash&gt;.br</c>).</summary>
    /// <param name="hash">The lower-case hex SHA-256.</param>
    /// <returns>The path.</returns>
    public string GetBlobPath(string hash)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hash);
        if (hash.Length != 64 || !hash.All(char.IsAsciiHexDigitLower))
        {
            throw new ArgumentException("A blob hash is 64 lower-case hex digits.", nameof(hash));
        }

        return Path.Combine(BlobDirectory, hash[..2], hash[2..4], hash + BlobExtension);
    }

    /// <summary>Opens the database, applies migrations and runs the crash-recovery sweep (otherwise done on first use).</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when the store is ready.</returns>
    public Task InitializeAsync(CancellationToken ct = default) => RunAsync(static _ => true, ct);

    /// <inheritdoc />
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    public async Task<VersionId> SnapshotAsync(string path, string reason, CancellationToken ct = default)
    {
        var info = await SnapshotAsync(new VersionSnapshotRequest(path, reason), ct).ConfigureAwait(false);
        return info?.Id ?? throw new FileNotFoundException("The file to snapshot does not exist.", path);
    }

    /// <inheritdoc />
    /// <exception cref="IOException">The file is larger than <see cref="VersionStoreOptions.MaxSnapshotFileBytes"/> or cannot be read.</exception>
    public async Task<VersionInfo?> SnapshotAsync(VersionSnapshotRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var full = VersionPaths.Normalize(request.Path);
        await InitializeAsync(ct).ConfigureAwait(false);
        var staged = await Task.Run(() => Stage(full, ct), ct).ConfigureAwait(false);
        if (staged is null)
        {
            return null;
        }

        try
        {
            return await RunAsync(c => CommitSnapshot(c, request, full, staged), ct).ConfigureAwait(false);
        }
        finally
        {
            if (!staged.Consumed)
            {
                VersionPaths.TryDelete(staged.TempPath);
            }
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<VersionInfo>> ListAsync(string path, CancellationToken ct = default)
    {
        var full = VersionPaths.Normalize(path);
        var identity = await Task.Run(() => _identity.TryGetIdentity(full), ct).ConfigureAwait(false);
        return await RunAsync<IReadOnlyList<VersionInfo>>(
            c =>
            {
                if (identity is not { } id)
                {
                    return Query(c, null, SelectVersion + " WHERE f.path_key = $k" + NewestFirst, ("$k", VersionPaths.Key(full)));
                }

                var (volume, hi, lo) = Split(id);
                return Query(
                    c,
                    null,
                    SelectVersion + " WHERE f.path_key = $k OR (f.volume = $v AND f.file_id_hi = $h AND f.file_id_lo = $l)" + NewestFirst,
                    ("$k", VersionPaths.Key(full)),
                    ("$v", volume),
                    ("$h", hi),
                    ("$l", lo));
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<VersionInfo>> ListByIdentityAsync(FileIdentity identity, CancellationToken ct = default)
    {
        var (volume, hi, lo) = Split(identity);
        return RunAsync<IReadOnlyList<VersionInfo>>(
            c => Query(c, null, SelectVersion + " WHERE f.volume = $v AND f.file_id_hi = $h AND f.file_id_lo = $l" + NewestFirst, ("$v", volume), ("$h", hi), ("$l", lo)),
            ct);
    }

    /// <inheritdoc />
    public Task<VersionInfo?> GetAsync(VersionId id, CancellationToken ct = default)
        => RunAsync(c => Query(c, null, SelectVersion + " WHERE v.id = $id", ("$id", id.Value)).FirstOrDefault(), ct);

    /// <inheritdoc />
    /// <remarks>The stream verifies the content's SHA-256 and length and throws <see cref="InvalidDataException"/> at the end when they differ.</remarks>
    /// <exception cref="InvalidDataException">The version's blob is missing from the store.</exception>
    public Task<Stream> OpenReadAsync(VersionId id, CancellationToken ct = default)
        => RunAsync<Stream>(
            c =>
            {
                string hash;
                long size;
                using (var cmd = Command(c, null, "SELECT hash, size FROM versions WHERE id = $id", ("$id", id.Value)))
                using (var reader = cmd.ExecuteReader())
                {
                    if (!reader.Read())
                    {
                        throw new KeyNotFoundException(string.Create(CultureInfo.InvariantCulture, $"Version {id.Value} does not exist."));
                    }

                    hash = reader.GetString(0);
                    size = reader.GetInt64(1);
                }

                FileStream file;
                try
                {
                    file = new FileStream(GetBlobPath(hash), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, BufferSize, FileOptions.SequentialScan);
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture, $"The content of version {id.Value} is missing from the store."), ex);
                }

                return new VerifyingReadStream(new BrotliStream(file, CompressionMode.Decompress), hash, size);
            },
            ct);

    /// <inheritdoc />
    /// <remarks>
    /// The content is decompressed into a temporary sibling of <paramref name="targetPath"/>, verified, flushed to disk and then
    /// moved over the target with <see cref="File.Replace(string, string, string?, bool)"/> (a plain move when the target does not
    /// exist or the volume cannot replace). Note that replacing gives the file a new NTFS file id
    /// (see <see cref="IVersionChainRebinder"/>).
    /// </remarks>
    public async Task RestoreAsync(VersionId id, string targetPath, CancellationToken ct = default)
    {
        var full = VersionPaths.Normalize(targetPath);
        var directory = Path.GetDirectoryName(full) ?? throw new ArgumentException("The target needs a directory.", nameof(targetPath));
        var source = await OpenReadAsync(id, ct).ConfigureAwait(false);
        await using (source.ConfigureAwait(false))
        {
            await Task.Run(
                async () =>
                {
                    Directory.CreateDirectory(directory);
                    var temp = Path.Combine(directory, string.Create(CultureInfo.InvariantCulture, $".{Path.GetFileName(full)}.{Guid.NewGuid():N}.restore"));
                    try
                    {
                        var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize, FileOptions.Asynchronous);
                        await using (output.ConfigureAwait(false))
                        {
                            await source.CopyToAsync(output, BufferSize, ct).ConfigureAwait(false);
                            output.Flush(flushToDisk: true);
                        }

                        ct.ThrowIfCancellationRequested();
                        ReplaceAtomically(temp, full);
                    }
                    catch
                    {
                        VersionPaths.TryDelete(temp);
                        throw;
                    }
                },
                ct).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    /// <remarks>Deleting a version that does not exist does nothing.</remarks>
    public Task DeleteAsync(VersionId id, CancellationToken ct = default)
        => RunAsync(
            c =>
            {
                using var tx = c.BeginTransaction();
                var stats = new DeleteStats();
                DeleteVersion(c, tx, id, stats);
                DeleteEmptyChains(c, tx);
                tx.Commit();
                DeleteUnreferencedBlobFiles(c, stats);
                return true;
            },
            ct);

    /// <inheritdoc />
    public Task<PruneReport> PruneAsync(RetentionPolicy policy, IReadOnlyCollection<VersionId> protectedVersions, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(protectedVersions);
        var keep = protectedVersions.ToHashSet();
        return RunAsync(
            c =>
            {
                using var tx = c.BeginTransaction();
                var candidates = new List<RetentionCandidate>();
                var missing = new Dictionary<long, bool>();
                using (var cmd = Command(c, tx, "SELECT v.id, v.file_id, v.created_utc, v.stored, v.hash, f.path FROM versions v JOIN files f ON f.id = v.file_id"))
                using (var reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        var id = new VersionId(reader.GetInt64(0));
                        var fileId = reader.GetInt64(1);
                        if (!missing.TryGetValue(fileId, out var gone))
                        {
                            // A deleted file's chain loses its pin on the newest version (it then ages out like any other).
                            gone = IsMissingFile(reader.GetString(5));
                            missing[fileId] = gone;
                        }

                        candidates.Add(new RetentionCandidate(
                            id,
                            fileId.ToString(CultureInfo.InvariantCulture),
                            new DateTimeOffset(reader.GetInt64(2), TimeSpan.Zero),
                            reader.GetInt64(3),
                            reader.GetString(4),
                            keep.Contains(id),
                            gone));
                    }
                }

                var plan = RetentionPlanner.Plan(candidates, policy, _time.GetUtcNow());
                if (plan.Prune.Count == 0)
                {
                    return PruneReport.Empty;
                }

                // No cancellation inside the loop: blob files are deleted as their last reference goes.
                var stats = new DeleteStats();
                var removed = new List<VersionId>(plan.Prune.Count);
                foreach (var id in plan.Prune)
                {
                    if (DeleteVersion(c, tx, id, stats))
                    {
                        removed.Add(id);
                    }
                }

                DeleteEmptyChains(c, tx);
                tx.Commit();
                DeleteUnreferencedBlobFiles(c, stats);
                _logger.LogInformation("Version Store pruned {Versions} versions and {Blobs} blobs ({Bytes} bytes).", removed.Count, stats.Blobs, stats.Bytes);
                return new PruneReport(removed, stats.Blobs, stats.Bytes);
            },
            ct);
    }

    /// <inheritdoc />
    public Task<int> DeleteAllAsync(CancellationToken ct = default)
        => RunAsync(
            c =>
            {
                using var tx = c.BeginTransaction();
                var ids = new List<VersionId>();
                using (var cmd = Command(c, tx, "SELECT id FROM versions ORDER BY id"))
                using (var reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        ids.Add(new VersionId(reader.GetInt64(0)));
                    }
                }

                var stats = new DeleteStats();
                var removed = 0;
                foreach (var id in ids)
                {
                    removed += DeleteVersion(c, tx, id, stats) ? 1 : 0;
                }

                DeleteEmptyChains(c, tx);
                tx.Commit();
                DeleteUnreferencedBlobFiles(c, stats);
                _logger.LogInformation("Version Store cleared: {Versions} versions and {Blobs} blobs ({Bytes} bytes) deleted.", removed, stats.Blobs, stats.Bytes);
                return removed;
            },
            ct);

    /// <inheritdoc />
    public Task<VersionStoreStats> StatsAsync(CancellationToken ct = default)
        => RunAsync(
            c => new VersionStoreStats(
                (int)Scalar(c, null, "SELECT COUNT(DISTINCT file_id) FROM versions"),
                (int)Scalar(c, null, "SELECT COUNT(*) FROM versions"),
                (int)Scalar(c, null, "SELECT COUNT(*) FROM blobs"),
                Scalar(c, null, "SELECT COALESCE(SUM(size), 0) FROM versions"),
                Scalar(c, null, "SELECT COALESCE(SUM(stored), 0) FROM blobs")),
            ct);

    /// <inheritdoc />
    /// <exception cref="KeyNotFoundException">No such version.</exception>
    public Task MarkAsync(VersionId id, VersionMark mark, CancellationToken ct = default)
    {
        if (!Enum.IsDefined(mark))
        {
            throw new ArgumentOutOfRangeException(nameof(mark), mark, "Unknown version mark.");
        }

        return RunAsync(
            c =>
            {
                using var tx = c.BeginTransaction();
                var fileId = ScalarOrNull(c, tx, "SELECT file_id FROM versions WHERE id = $id", ("$id", id.Value))
                    ?? throw new KeyNotFoundException(string.Create(CultureInfo.InvariantCulture, $"Version {id.Value} does not exist."));
                SetMark(c, tx, fileId, id, mark);
                tx.Commit();
                return true;
            },
            ct);
    }

    /// <inheritdoc />
    public async Task<bool> RebindIdentityAsync(FileIdentity previous, string path, CancellationToken ct = default)
    {
        var full = VersionPaths.Normalize(path);
        var current = await Task.Run(() => _identity.TryGetIdentity(full), ct).ConfigureAwait(false) ?? FileIdentity.FromPath(full);
        return await RunAsync(
            c =>
            {
                using var tx = c.BeginTransaction();
                if (FindChain(c, tx, previous) is not { } chain)
                {
                    return false;
                }

                if (current != previous)
                {
                    if (FindChain(c, tx, current) is { } other && other != chain)
                    {
                        Exec(c, tx, "UPDATE versions SET file_id = $old WHERE file_id = $new", ("$old", chain), ("$new", other));
                        Exec(c, tx, "DELETE FROM files WHERE id = $new", ("$new", other));
                        foreach (var mark in (ReadOnlySpan<VersionMark>)[VersionMark.LastOpened, VersionMark.LastSaved])
                        {
                            Exec(
                                c,
                                tx,
                                "UPDATE versions SET mark = 0 WHERE file_id = $f AND mark = $m AND id <> (SELECT MAX(id) FROM versions WHERE file_id = $f AND mark = $m)",
                                ("$f", chain),
                                ("$m", (int)mark));
                        }
                    }

                    var (volume, hi, lo) = Split(current);
                    Exec(
                        c,
                        tx,
                        "UPDATE files SET volume = $v, file_id_hi = $h, file_id_lo = $l, path_keyed = $pk WHERE id = $id",
                        ("$v", volume),
                        ("$h", hi),
                        ("$l", lo),
                        ("$pk", current.IsPathKeyed ? 1 : 0),
                        ("$id", chain));
                }

                Exec(c, tx, "UPDATE files SET path = $p, path_key = $k WHERE id = $id", ("$p", full), ("$k", VersionPaths.Key(full)), ("$id", chain));
                tx.Commit();
                return true;
            },
            ct).ConfigureAwait(false);
    }

    /// <summary>Closes the database. Pending operations fail with <see cref="ObjectDisposedException"/>.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _gate.Wait();
        try
        {
            CloseConnection();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Closes the database after the running operation finished.</summary>
    /// <returns>A task that completes when closed.</returns>
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            CloseConnection();
        }
        finally
        {
            _gate.Release();
        }
    }

    internal static void ReplaceAtomically(string temp, string target)
    {
        if (File.Exists(target))
        {
            try
            {
                // Replace keeps the target's ACL, attributes, alternate streams and creation time.
                File.Replace(temp, target, destinationBackupFileName: null, ignoreMetadataErrors: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                // Fall back to a plain move (file systems without ReplaceFile support); a locked target fails there too.
            }
        }

        File.Move(temp, target, overwrite: true);
    }

    private static (long Volume, long Hi, long Lo) Split(FileIdentity identity)
        => (unchecked((long)identity.VolumeSerialNumber), unchecked((long)(ulong)(identity.FileId >> 64)), unchecked((long)(ulong)identity.FileId));

    private static SqliteCommand Command(SqliteConnection c, SqliteTransaction? tx, string sql, params ReadOnlySpan<(string Name, object? Value)> args)
    {
        var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in args)
        {
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return cmd;
    }

    private static int Exec(SqliteConnection c, SqliteTransaction? tx, string sql, params ReadOnlySpan<(string Name, object? Value)> args)
    {
        using var cmd = Command(c, tx, sql, args);
        return cmd.ExecuteNonQuery();
    }

    private static long Scalar(SqliteConnection c, SqliteTransaction? tx, string sql, params ReadOnlySpan<(string Name, object? Value)> args)
        => ScalarOrNull(c, tx, sql, args) ?? 0;

    private static long? ScalarOrNull(SqliteConnection c, SqliteTransaction? tx, string sql, params ReadOnlySpan<(string Name, object? Value)> args)
    {
        using var cmd = Command(c, tx, sql, args);
        var value = cmd.ExecuteScalar();
        return value is null or DBNull ? null : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    private static List<VersionInfo> Query(SqliteConnection c, SqliteTransaction? tx, string sql, params ReadOnlySpan<(string Name, object? Value)> args)
    {
        using var cmd = Command(c, tx, sql, args);
        using var reader = cmd.ExecuteReader();
        var list = new List<VersionInfo>();
        while (reader.Read())
        {
            var mark = (VersionMark)reader.GetInt32(6);
            list.Add(new VersionInfo(
                new VersionId(reader.GetInt64(0)),
                reader.GetString(1),
                new DateTimeOffset(reader.GetInt64(2), TimeSpan.Zero),
                reader.GetString(3),
                reader.GetInt64(4),
                reader.GetString(5))
            {
                Mark = Enum.IsDefined(mark) ? mark : VersionMark.None,
                StoredBytes = reader.GetInt64(7),
                Label = reader.IsDBNull(8) ? null : reader.GetString(8),
                Identity = new FileIdentity(unchecked((ulong)reader.GetInt64(9)), new UInt128(unchecked((ulong)reader.GetInt64(10)), unchecked((ulong)reader.GetInt64(11))))
                {
                    IsPathKeyed = reader.GetInt64(12) != 0,
                },
                DocumentKind = reader.IsDBNull(13) ? null : (DocumentKind)reader.GetInt32(13),
            });
        }

        return list;
    }

    private static long? FindChain(SqliteConnection c, SqliteTransaction tx, FileIdentity identity)
    {
        var (volume, hi, lo) = Split(identity);
        return ScalarOrNull(c, tx, "SELECT id FROM files WHERE volume = $v AND file_id_hi = $h AND file_id_lo = $l", ("$v", volume), ("$h", hi), ("$l", lo));
    }

    private static void SetMark(SqliteConnection c, SqliteTransaction tx, long chain, VersionId id, VersionMark mark)
    {
        if (mark is VersionMark.LastOpened or VersionMark.LastSaved)
        {
            Exec(c, tx, "UPDATE versions SET mark = 0 WHERE file_id = $f AND mark = $m AND id <> $id", ("$f", chain), ("$m", (int)mark), ("$id", id.Value));
        }

        Exec(c, tx, "UPDATE versions SET mark = $m WHERE id = $id", ("$m", (int)mark), ("$id", id.Value));
    }

    private static void DeleteEmptyChains(SqliteConnection c, SqliteTransaction tx)
        => Exec(c, tx, "DELETE FROM files WHERE NOT EXISTS (SELECT 1 FROM versions WHERE versions.file_id = files.id)");

    private static IEnumerable<string> SafeEnumerate(string directory, string pattern, SearchOption option)
    {
        try
        {
            return Directory.Exists(directory) ? Directory.EnumerateFiles(directory, pattern, option).ToArray() : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private void CloseConnection()
    {
        _disposed = true;
        _connection?.Dispose();
        _connection = null;
    }

    private Task<T> RunAsync<T>(Func<SqliteConnection, T> work, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Task.Run(
            async () =>
            {
                await _gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    ct.ThrowIfCancellationRequested();
                    return work(EnsureOpen());
                }
                finally
                {
                    _gate.Release();
                }
            },
            ct);
    }

    private SqliteConnection EnsureOpen()
    {
        if (_connection is not null)
        {
            return _connection;
        }

        Directory.CreateDirectory(BlobDirectory);
        Directory.CreateDirectory(StagingDirectory);
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = 30,
        };
        var connection = new SqliteConnection(builder.ToString());
        try
        {
            connection.Open();
            Exec(connection, null, "PRAGMA journal_mode = WAL;");
            Exec(connection, null, "PRAGMA synchronous = FULL; PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 10000;");
            Migrate(connection);
            Sweep(connection);
        }
        catch
        {
            connection.Dispose();
            throw;
        }

        _connection = connection;
        return connection;
    }

    private void Migrate(SqliteConnection c)
    {
        var current = (int)Scalar(c, null, "PRAGMA user_version;");
        if (current > SchemaVersion)
        {
            throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"{DatabasePath} has schema version {current}, newer than this app's {SchemaVersion}."));
        }

        for (var version = current; version < Migrations.Length; version++)
        {
            using var tx = c.BeginTransaction();
            Exec(c, tx, Migrations[version]);
            Exec(c, tx, string.Create(CultureInfo.InvariantCulture, $"PRAGMA user_version = {version + 1};"));
            tx.Commit();
            _logger.LogInformation("Version Store schema migrated to {Version}.", version + 1);
        }
    }

    private void Sweep(SqliteConnection c)
    {
        var cutoff = DateTime.UtcNow - _options.OrphanGracePeriod;
        foreach (var file in SafeEnumerate(StagingDirectory, "*", SearchOption.TopDirectoryOnly))
        {
            if (File.GetLastWriteTimeUtc(file) <= cutoff)
            {
                VersionPaths.TryDelete(file);
            }
        }

        using var tx = c.BeginTransaction();
        Exec(c, tx, "UPDATE blobs SET refs = (SELECT COUNT(*) FROM versions WHERE versions.hash = blobs.hash)");

        var known = new HashSet<string>(StringComparer.Ordinal);
        var missing = new List<string>();
        var unreferenced = new List<string>();
        using (var cmd = Command(c, tx, "SELECT hash, refs FROM blobs"))
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                var hash = reader.GetString(0);
                if (!File.Exists(GetBlobPath(hash)))
                {
                    missing.Add(hash);
                }
                else if (reader.GetInt64(1) <= 0)
                {
                    unreferenced.Add(hash);
                }
                else
                {
                    known.Add(hash);
                }
            }
        }

        foreach (var hash in missing)
        {
            var lost = Exec(c, tx, "DELETE FROM versions WHERE hash = $h", ("$h", hash));
            Exec(c, tx, "DELETE FROM blobs WHERE hash = $h", ("$h", hash));
            if (lost > 0)
            {
                _logger.LogWarning("Version Store: blob {Hash} is missing; dropped {Count} unreadable versions.", hash, lost);
            }
        }

        foreach (var hash in unreferenced)
        {
            Exec(c, tx, "DELETE FROM blobs WHERE hash = $h", ("$h", hash));
            VersionPaths.TryDelete(GetBlobPath(hash));
        }

        DeleteEmptyChains(c, tx);

        // Blob files without a row (a crash between the blob write and the row insert). Done while holding the write lock so
        // another instance cannot reference such a file concurrently.
        var orphans = 0;
        foreach (var file in SafeEnumerate(BlobDirectory, "*" + BlobExtension, SearchOption.AllDirectories))
        {
            if (!known.Contains(Path.GetFileNameWithoutExtension(file)) && File.GetLastWriteTimeUtc(file) <= cutoff && VersionPaths.TryDelete(file))
            {
                orphans++;
            }
        }

        tx.Commit();
        if (orphans > 0 || missing.Count > 0 || unreferenced.Count > 0)
        {
            _logger.LogWarning("Version Store recovery: removed {Orphans} orphan blob files, {Missing} rows without blobs, {Unreferenced} unreferenced blobs.", orphans, missing.Count, unreferenced.Count);
        }
    }

    private StagedBlob? Stage(string full, CancellationToken ct)
    {
        FileStream source;
        try
        {
            source = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, BufferSize, FileOptions.SequentialScan);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }

        using (source)
        {
            if (source.Length > _options.MaxSnapshotFileBytes)
            {
                throw new IOException(string.Create(CultureInfo.InvariantCulture, $"{full} ({source.Length} bytes) exceeds the Version Store limit of {_options.MaxSnapshotFileBytes} bytes."));
            }

            var identity = _identity.TryGetIdentity(full) ?? FileIdentity.FromPath(full);
            Directory.CreateDirectory(StagingDirectory);
            var temp = Path.Combine(StagingDirectory, Guid.NewGuid().ToString("N") + ".tmp");
            var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
            try
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long size = 0;
                long stored;
                using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize))
                {
                    using (var brotli = new BrotliStream(output, CompressionLevel.Optimal, leaveOpen: true))
                    {
                        int read;
                        while ((read = source.Read(buffer, 0, BufferSize)) > 0)
                        {
                            ct.ThrowIfCancellationRequested();
                            hash.AppendData(buffer, 0, read);
                            brotli.Write(buffer, 0, read);
                            size += read;
                            if (size > _options.MaxSnapshotFileBytes)
                            {
                                throw new IOException(string.Create(CultureInfo.InvariantCulture, $"{full} grew beyond the Version Store limit of {_options.MaxSnapshotFileBytes} bytes."));
                            }
                        }
                    }

                    // Durable before it can become a blob (and therefore before any row references it).
                    output.Flush(flushToDisk: true);
                    stored = output.Length;
                }

                return new StagedBlob(temp, Convert.ToHexStringLower(hash.GetHashAndReset()), size, stored, identity);
            }
            catch
            {
                VersionPaths.TryDelete(temp);
                throw;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    private VersionInfo CommitSnapshot(SqliteConnection c, VersionSnapshotRequest request, string full, StagedBlob staged)
    {
        using var tx = c.BeginTransaction();
        var chain = ResolveChain(c, tx, staged.Identity, full, request.Kind);
        if (request.SkipIfUnchanged)
        {
            var newest = Query(c, tx, SelectVersion + " WHERE v.file_id = $f" + NewestFirst + " LIMIT 1", ("$f", chain)).FirstOrDefault();
            if (newest is not null && string.Equals(newest.ContentHash, staged.Hash, StringComparison.Ordinal))
            {
                if (request.Mark == VersionMark.None || newest.Mark == request.Mark)
                {
                    tx.Commit();
                    return newest;
                }

                if (newest.Mark == VersionMark.None)
                {
                    SetMark(c, tx, chain, newest.Id, request.Mark);
                    tx.Commit();
                    return newest with { Mark = request.Mark };
                }

                // The newest version already carries another mark: store a row sharing its blob below.
            }
        }

        var stored = EnsureBlob(c, tx, staged);
        var id = new VersionId(Scalar(
            c,
            tx,
            "INSERT INTO versions(file_id, created_utc, reason, mark, size, stored, hash, label, path) VALUES($f, $c, $r, 0, $s, $st, $h, $lb, $p) RETURNING id",
            ("$f", chain),
            ("$c", _time.GetUtcNow().UtcTicks),
            ("$r", request.Reason),
            ("$s", staged.Size),
            ("$st", stored),
            ("$h", staged.Hash),
            ("$lb", request.Label),
            ("$p", full)));
        if (request.Mark != VersionMark.None)
        {
            SetMark(c, tx, chain, id, request.Mark);
        }

        var info = Query(c, tx, SelectVersion + " WHERE v.id = $id", ("$id", id.Value))[0];
        tx.Commit();
        return info;
    }

    private long ResolveChain(SqliteConnection c, SqliteTransaction tx, FileIdentity identity, string full, DocumentKind? kind)
    {
        var (volume, hi, lo) = Split(identity);
        long? chain = null;
        string? path = null;
        var hasKind = false;
        using (var cmd = Command(c, tx, "SELECT id, path, kind FROM files WHERE volume = $v AND file_id_hi = $h AND file_id_lo = $l", ("$v", volume), ("$h", hi), ("$l", lo)))
        using (var reader = cmd.ExecuteReader())
        {
            if (reader.Read())
            {
                chain = reader.GetInt64(0);
                path = reader.GetString(1);
                hasKind = !reader.IsDBNull(2);
            }
        }

        if (chain is { } existing)
        {
            if (!string.Equals(path, full, StringComparison.Ordinal))
            {
                // Same identity, new path: the file was renamed or moved on its volume. The chain follows it.
                Exec(c, tx, "UPDATE files SET path = $p, path_key = $k WHERE id = $id", ("$p", full), ("$k", VersionPaths.Key(full)), ("$id", existing));
            }

            if (!hasKind && kind is { } k)
            {
                Exec(c, tx, "UPDATE files SET kind = $kind WHERE id = $id", ("$kind", (int)k), ("$id", existing));
            }

            return existing;
        }

        return Scalar(
            c,
            tx,
            "INSERT INTO files(volume, file_id_hi, file_id_lo, path, path_key, path_keyed, kind, created) VALUES($v, $h, $l, $p, $k, $pk, $kind, $c) RETURNING id",
            ("$v", volume),
            ("$h", hi),
            ("$l", lo),
            ("$p", full),
            ("$k", VersionPaths.Key(full)),
            ("$pk", identity.IsPathKeyed ? 1 : 0),
            ("$kind", kind is { } kk ? (int)kk : null),
            ("$c", _time.GetUtcNow().UtcTicks));
    }

    private long EnsureBlob(SqliteConnection c, SqliteTransaction tx, StagedBlob staged)
    {
        var target = GetBlobPath(staged.Hash);
        long stored;
        if (File.Exists(target))
        {
            stored = new FileInfo(target).Length;
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Move(staged.TempPath, target, overwrite: true);
            staged.Consumed = true;
            stored = staged.StoredBytes;
        }

        if (Exec(c, tx, "UPDATE blobs SET refs = refs + 1, stored = $st WHERE hash = $h", ("$st", stored), ("$h", staged.Hash)) == 0)
        {
            Exec(c, tx, "INSERT INTO blobs(hash, size, stored, refs) VALUES($h, $s, $st, 1)", ("$h", staged.Hash), ("$s", staged.Size), ("$st", stored));
        }

        return stored;
    }

    private bool DeleteVersion(SqliteConnection c, SqliteTransaction tx, VersionId id, DeleteStats stats)
    {
        string? hash;
        using (var cmd = Command(c, tx, "SELECT hash FROM versions WHERE id = $id", ("$id", id.Value)))
        {
            hash = cmd.ExecuteScalar() as string;
        }

        if (hash is null)
        {
            return false;
        }

        Exec(c, tx, "DELETE FROM versions WHERE id = $id", ("$id", id.Value));
        Exec(c, tx, "UPDATE blobs SET refs = refs - 1 WHERE hash = $h", ("$h", hash));
        long refs = 0, stored = 0;
        using (var cmd = Command(c, tx, "SELECT refs, stored FROM blobs WHERE hash = $h", ("$h", hash)))
        using (var reader = cmd.ExecuteReader())
        {
            if (reader.Read())
            {
                refs = reader.GetInt64(0);
                stored = reader.GetInt64(1);
            }
        }

        if (refs <= 0)
        {
            // GC: the row goes now; the file only after the transaction commits (DeleteUnreferencedBlobFiles), so a rollback
            // never leaves rows whose blob is gone.
            Exec(c, tx, "DELETE FROM blobs WHERE hash = $h", ("$h", hash));
            stats.PendingBlobFiles.Add(hash);
            stats.Blobs++;
            stats.Bytes += stored;
        }

        return true;
    }

    /// <summary>
    /// Deletes the blob files of hashes whose rows a committed transaction removed. Each is re-checked under a new write
    /// transaction, so a writer that started sharing the hash again in between (another instance) keeps its file; a crash
    /// before this point only leaves orphan files, which the start-up sweep removes.
    /// </summary>
    // Only a definite "not there" counts: an unplugged drive or an unreachable share keeps its chains pinned.
    private static bool IsMissingFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                return false;
            }

            var root = Path.GetPathRoot(path);
            return !string.IsNullOrEmpty(root) && Directory.Exists(root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private void DeleteUnreferencedBlobFiles(SqliteConnection c, DeleteStats stats)
    {
        if (stats.PendingBlobFiles.Count == 0)
        {
            return;
        }

        try
        {
            using var tx = c.BeginTransaction();
            foreach (var hash in stats.PendingBlobFiles)
            {
                using var cmd = Command(c, tx, "SELECT COUNT(*) FROM blobs WHERE hash = $h", ("$h", hash));
                if (Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
                {
                    VersionPaths.TryDelete(GetBlobPath(hash));
                }
            }

            tx.Commit();
        }
        catch (SqliteException ex)
        {
            _logger.LogWarning(ex, "Version Store: unreferenced blob files are left for the start-up sweep.");
        }
    }

    private sealed class DeleteStats
    {
        public List<string> PendingBlobFiles { get; } = [];

        public int Blobs { get; set; }

        public long Bytes { get; set; }
    }

    private sealed class StagedBlob(string tempPath, string hash, long size, long storedBytes, FileIdentity identity)
    {
        public string TempPath { get; } = tempPath;

        public string Hash { get; } = hash;

        public long Size { get; } = size;

        public long StoredBytes { get; } = storedBytes;

        public FileIdentity Identity { get; } = identity;

        public bool Consumed { get; set; }
    }
}
