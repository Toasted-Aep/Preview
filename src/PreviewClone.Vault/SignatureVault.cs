using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PreviewClone.Core.Abstractions.Signatures;
using PreviewClone.Vault.Serialization;
using PreviewClone.Vault.Storage;
using PreviewClone.Vault.Sync;

namespace PreviewClone.Vault;

/// <summary>
/// The Signature Vault (M3-DESIGN §7). Local store: <c>%AppData%\PreviewClone\SignatureVault\vault.bin</c>, JSON protected with
/// DPAPI (CurrentUser), written atomically under an in-process gate plus a cross-process lock file; deletions are kept as
/// tombstones so they sync. Optional sync mirrors the vault to <c>Preview.signatures.vault</c> in a user-chosen folder,
/// encrypted with AES-256-GCM under a key derived from the vault passphrase (PBKDF2-SHA256, 600 000 iterations, random salt);
/// only the derived key is cached, DPAPI-protected, in <c>sync.bin</c>. Merging is three-way per signature (see
/// <see cref="VaultMerger"/>): last writer wins by <see cref="VectorSignature.ModifiedAt"/>, an edit beats a concurrent
/// delete, and the losing version of a two-sided edit is kept as a copy.
/// </summary>
/// <remarks>
/// A <c>vault.bin</c> that cannot be decrypted or parsed is moved aside (<c>vault.bin.corrupt-…</c>) and the vault starts
/// empty. Conflict-copy names get the English suffix <c>" (conflict copy)"</c>.
/// </remarks>
public sealed class SignatureVault : ISignatureVault
{
    /// <summary>The local vault file name.</summary>
    public const string VaultFileName = "vault.bin";

    /// <summary>The cached sync configuration file name.</summary>
    public const string SyncConfigFileName = "sync.bin";

    /// <summary>The sync file name inside the user's sync folder.</summary>
    public const string SyncFileName = "Preview.signatures.vault";

    /// <summary>The name of the sync file in version 0.1.0. A folder that has only such a file goes on using it.</summary>
    internal const string FirstSyncFileName = "PreviewClone.signatures.vault";

    private const string LockFileName = "vault.lock";
    internal static readonly byte[] VaultEntropy = Encoding.UTF8.GetBytes("PreviewClone.SignatureVault.v1");
    internal static readonly byte[] SyncKeyEntropy = Encoding.UTF8.GetBytes("PreviewClone.SignatureVault.SyncKey.v1");
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(10);

    private readonly VaultStorageOptions options;
    private readonly TimeProvider time;
    private readonly ILogger logger;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Lock syncConfigLock = new();
    private SyncConfigDto? syncConfig;
    private bool syncConfigLoaded;

    /// <summary>Initializes the vault.</summary>
    /// <param name="options">The storage options (default root <c>%AppData%\PreviewClone</c>).</param>
    /// <param name="timeProvider">The clock for modification and deletion times.</param>
    /// <param name="logger">The logger.</param>
    public SignatureVault(VaultStorageOptions? options = null, TimeProvider? timeProvider = null, ILogger<SignatureVault>? logger = null)
    {
        this.options = options ?? new VaultStorageOptions();
        time = timeProvider ?? TimeProvider.System;
        this.logger = (ILogger?)logger ?? NullLogger.Instance;
    }

    /// <inheritdoc/>
    public event EventHandler? Changed;

    /// <summary>Gets the local vault file path.</summary>
    public string VaultFilePath => Path.Combine(options.SignatureVaultFolder, VaultFileName);

    /// <summary>Gets the configured sync folder, or <see langword="null"/> when sync is off.</summary>
    public string? SyncFolder => CurrentSyncConfig?.Folder;

    /// <inheritdoc/>
    public bool IsSyncConfigured => CurrentSyncConfig is not null;

    private string SyncConfigPath => Path.Combine(options.SignatureVaultFolder, SyncConfigFileName);

    private string LockPath => Path.Combine(options.SignatureVaultFolder, LockFileName);

    private SyncConfigDto? CurrentSyncConfig
    {
        get
        {
            lock (syncConfigLock)
            {
                if (!syncConfigLoaded)
                {
                    syncConfig = LoadSyncConfig();
                    syncConfigLoaded = true;
                }

                return syncConfig;
            }
        }

        set
        {
            lock (syncConfigLock)
            {
                syncConfig = value;
                syncConfigLoaded = true;
            }
        }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<VectorSignature>> ListAsync(CancellationToken ct = default)
    {
        var doc = await LockedAsync(c => LoadVaultAsync(c), ct).ConfigureAwait(false);
        var result = new List<VectorSignature>(doc.Signatures.Count);
        foreach (var dto in doc.Signatures)
        {
            try
            {
                result.Add(SignatureMapper.FromDto(dto));
            }
            catch (InvalidDataException ex)
            {
                // Kept in the file untouched (a newer build may read it); just not listed.
                logger.LogWarning(ex, "Skipping unreadable signature {Id}.", dto.Id);
            }
        }

        return result.OrderByDescending(s => s.CreatedAt).ThenBy(s => s.Id).ToArray();
    }

    /// <inheritdoc/>
    public async Task AddAsync(VectorSignature signature, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(signature);
        var dto = SignatureMapper.ToDto(signature);
        await LockedAsync(
            async c =>
            {
                var doc = await LoadVaultAsync(c).ConfigureAwait(false);
                doc.Signatures.RemoveAll(s => s.Id == dto.Id);
                doc.Tombstones.RemoveAll(t => t.Id == dto.Id);
                doc.Signatures.Add(dto);
                await SaveVaultAsync(doc, c).ConfigureAwait(false);
                return true;
            },
            ct).ConfigureAwait(false);
        OnChanged();
    }

    /// <inheritdoc/>
    public async Task RenameAsync(Guid id, string name, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        await LockedAsync(
            async c =>
            {
                var doc = await LoadVaultAsync(c).ConfigureAwait(false);
                var index = doc.Signatures.FindIndex(s => s.Id == id);
                if (index < 0)
                {
                    throw new KeyNotFoundException($"No signature with id {id} is in the vault.");
                }

                var current = doc.Signatures[index];
                var renamed = SignatureMapper.FromDto(current).Rename(name, NextTimestamp(current.ModifiedAt));
                doc.Signatures[index] = SignatureMapper.ToDto(renamed);
                await SaveVaultAsync(doc, c).ConfigureAwait(false);
                return true;
            },
            ct).ConfigureAwait(false);
        OnChanged();
    }

    /// <inheritdoc/>
    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        var removed = await LockedAsync(
            async c =>
            {
                var doc = await LoadVaultAsync(c).ConfigureAwait(false);
                var current = doc.Signatures.Find(s => s.Id == id);
                if (current is null)
                {
                    return false;
                }

                doc.Signatures.Remove(current);
                doc.Tombstones.RemoveAll(t => t.Id == id);
                doc.Tombstones.Add(new TombstoneDto { Id = id, DeletedAt = NextTimestamp(current.ModifiedAt) });
                await SaveVaultAsync(doc, c).ConfigureAwait(false);
                return true;
            },
            ct).ConfigureAwait(false);
        if (removed)
        {
            OnChanged();
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// When the folder already holds a sync file the passphrase must unlock it (a wrong passphrase throws
    /// <see cref="CryptographicException"/> and leaves the configuration unchanged). A file in that place that is not a
    /// readable vault (foreign, damaged, newer format) is moved aside as <c>Preview.signatures.vault.bak-…</c> and a new
    /// sync file is started. Reconfiguring clears the merge base, so the first sync treats every difference as a conflict
    /// (nothing is lost).
    /// </remarks>
    /// <exception cref="DirectoryNotFoundException">The folder does not exist.</exception>
    /// <exception cref="CryptographicException">The passphrase does not unlock the existing sync file.</exception>
    public async Task ConfigureSyncAsync(string? syncFolder, string? passphrase, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(syncFolder) || string.IsNullOrEmpty(passphrase))
        {
            await LockedAsync(
                async c =>
                {
                    if (!AtomicFile.TryDelete(SyncConfigPath))
                    {
                        throw new IOException("The signature sync settings could not be removed.");
                    }

                    CurrentSyncConfig = null;
                    await ClearSyncBaseAsync(c).ConfigureAwait(false);
                    return true;
                },
                ct).ConfigureAwait(false);
            return;
        }

        var folder = Path.GetFullPath(syncFolder);
        if (!Directory.Exists(folder))
        {
            throw new DirectoryNotFoundException($"The sync folder does not exist: {folder}");
        }

        var syncPath = SyncPathIn(folder);
        var existing = await AtomicFile.TryReadAllBytesAsync(syncPath, ct).ConfigureAwait(false);
        byte[] salt;
        int iterations;
        var startFresh = true;
        SyncFileHeader? header = null;
        if (existing is not null && SyncFileFormat.TryReadHeader(existing, out header, out _) && header!.Iterations >= options.MinimumPbkdf2Iterations)
        {
            salt = header.Salt;
            iterations = header.Iterations;
            startFresh = false;
        }
        else
        {
            salt = RandomNumberGenerator.GetBytes(SyncFileFormat.SaltSize);
            iterations = Math.Max(options.Pbkdf2Iterations, options.MinimumPbkdf2Iterations);
        }

        var master = await Task.Run(() => SyncFileFormat.DeriveMasterKey(passphrase, salt, iterations), ct).ConfigureAwait(false);
        if (!startFresh)
        {
            if (!SyncFileFormat.KeyMatches(header!, master))
            {
                CryptographicOperations.ZeroMemory(master);
                throw new CryptographicException("The passphrase does not unlock the existing signature sync file.");
            }

            try
            {
                CryptographicOperations.ZeroMemory(SyncFileFormat.Decrypt(existing!, master));
            }
            catch (CryptographicException ex)
            {
                // Right passphrase, damaged payload: keep the bytes aside and start a new file with the same key.
                logger.LogWarning(ex, "The signature sync file is damaged; it is set aside and a new one is started.");
                startFresh = true;
            }
        }

        await LockedAsync(
            async c =>
            {
                if (startFresh && existing is not null && File.Exists(syncPath))
                {
                    var backup = AtomicFile.MoveAside(syncPath, "bak", time.GetUtcNow())
                        ?? throw new IOException("The existing signature sync file could not be set aside.");
                    logger.LogWarning("An unreadable signature sync file was moved to {Backup}.", backup);
                }

                var config = new SyncConfigDto { Folder = folder, Salt = salt, Iterations = iterations, MasterKey = master };
                var json = JsonSerializer.SerializeToUtf8Bytes(config, VaultJsonContext.Default.SyncConfigDto);
                await ProtectedFile.WriteAsync(SyncConfigPath, json, SyncKeyEntropy, c).ConfigureAwait(false);
                CurrentSyncConfig = config;
                await ClearSyncBaseAsync(c).ConfigureAwait(false);
                return true;
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<SignatureSyncReport> SyncAsync(CancellationToken ct = default)
    {
        var config = CurrentSyncConfig;
        if (config is null)
        {
            return SignatureSyncReport.NotConfigured;
        }

        SignatureSyncReport report;
        bool localChanged;
        try
        {
            (report, localChanged) = await LockedAsync(c => SyncCoreAsync(config, c), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException or CryptographicException)
        {
            logger.LogWarning(ex, "Signature sync failed.");
            return new SignatureSyncReport(0, 0, 0, 0, $"The sync folder could not be read or written: {ex.Message}");
        }

        if (localChanged)
        {
            OnChanged();
        }

        return report;
    }

    private static string SyncPathIn(string folder)
    {
        var path = Path.Combine(folder, SyncFileName);
        var first = Path.Combine(folder, FirstSyncFileName);
        return !File.Exists(path) && File.Exists(first) ? first : path;
    }

    private async Task<(SignatureSyncReport Report, bool LocalChanged)> SyncCoreAsync(SyncConfigDto config, CancellationToken ct)
    {
        if (!Directory.Exists(config.Folder))
        {
            return (new SignatureSyncReport(0, 0, 0, 0, "The sync folder is not available."), false);
        }

        var syncPath = SyncPathIn(config.Folder);
        var remoteBytes = await AtomicFile.TryReadAllBytesAsync(syncPath, ct).ConfigureAwait(false);
        var remote = new SyncPayloadDto();
        if (remoteBytes is not null)
        {
            if (!SyncFileFormat.TryReadHeader(remoteBytes, out var header, out var headerError))
            {
                return (new SignatureSyncReport(0, 0, 0, 0, headerError), false);
            }

            if (!header!.Salt.AsSpan().SequenceEqual(config.Salt) || header.Iterations != config.Iterations || !SyncFileFormat.KeyMatches(header, config.MasterKey))
            {
                return (new SignatureSyncReport(0, 0, 0, 0, "The signature sync file was set up again with a different passphrase. Enter the passphrase in Settings to resume sync."), false);
            }

            byte[] plaintext;
            try
            {
                plaintext = SyncFileFormat.Decrypt(remoteBytes, config.MasterKey);
            }
            catch (CryptographicException ex)
            {
                logger.LogWarning(ex, "The signature sync file failed authentication.");
                return (new SignatureSyncReport(0, 0, 0, 0, "The signature sync file is damaged or was modified outside Preview; nothing was changed."), false);
            }

            try
            {
                remote = JsonSerializer.Deserialize(plaintext, VaultJsonContext.Default.SyncPayloadDto) ?? new SyncPayloadDto();
            }
            catch (JsonException ex)
            {
                logger.LogWarning(ex, "The signature sync payload is not valid JSON.");
                return (new SignatureSyncReport(0, 0, 0, 0, "The signature sync file is damaged; nothing was changed."), false);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }

        var doc = await LoadVaultAsync(ct).ConfigureAwait(false);
        var localEntries = VaultEntry.Index(doc.Signatures, doc.Tombstones);
        var remoteEntries = VaultEntry.Index(remote.Signatures ?? [], remote.Tombstones ?? []);
        var result = VaultMerger.Merge(localEntries, remoteEntries, doc.SyncBase, time.GetUtcNow() - options.TombstoneRetention);

        var signatures = result.Entries.Values.Where(e => e.IsLive).Select(e => e.Signature!).ToList();
        var tombstones = result.Entries.Values.Where(e => !e.IsLive).Select(e => e.Tombstone!).ToList();
        if (result.RemoteChanged || remoteBytes is null)
        {
            var payload = JsonSerializer.SerializeToUtf8Bytes(new SyncPayloadDto { Signatures = signatures, Tombstones = tombstones }, VaultJsonContext.Default.SyncPayloadDto);
            try
            {
                var file = SyncFileFormat.Encrypt(payload, config.MasterKey, config.Salt, config.Iterations);
                await AtomicFile.WriteAllBytesAsync(syncPath, file, ct).ConfigureAwait(false);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(payload);
            }
        }

        var newBase = result.Entries.ToDictionary(kv => kv.Key, kv => kv.Value.Hash);
        var baseChanged = newBase.Count != doc.SyncBase.Count || newBase.Any(kv => !doc.SyncBase.TryGetValue(kv.Key, out var h) || h != kv.Value);
        if (result.LocalChanged || baseChanged)
        {
            doc.Signatures = signatures;
            doc.Tombstones = tombstones;
            doc.SyncBase = newBase;
            await SaveVaultAsync(doc, ct, pruneTombstones: false).ConfigureAwait(false);
        }

        return (new SignatureSyncReport(result.Added, result.Updated, result.Deleted, result.Conflicts), result.LocalChanged);
    }

    private async Task<T> LockedAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var fileLock = await FileLock.AcquireAsync(LockPath, LockTimeout, ct).ConfigureAwait(false);
            return await action(ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<VaultFileDto> LoadVaultAsync(CancellationToken ct)
    {
        byte[]? json;
        try
        {
            json = await ProtectedFile.ReadAsync(VaultFilePath, VaultEntropy, ct).ConfigureAwait(false);
        }
        catch (CryptographicException ex)
        {
            return Quarantine(ex);
        }

        if (json is null)
        {
            return new VaultFileDto();
        }

        try
        {
            var doc = JsonSerializer.Deserialize(json, VaultJsonContext.Default.VaultFileDto) ?? throw new JsonException("The vault is empty.");
            doc.Signatures ??= [];
            doc.Tombstones ??= [];
            doc.SyncBase ??= [];
            doc.Signatures.RemoveAll(s => s is null);
            doc.Tombstones.RemoveAll(t => t is null);
            return doc;
        }
        catch (JsonException ex)
        {
            return Quarantine(ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(json);
        }
    }

    private VaultFileDto Quarantine(Exception ex)
    {
        var backup = AtomicFile.MoveAside(VaultFilePath, "corrupt", time.GetUtcNow());
        logger.LogError(ex, "The signature vault could not be read; it was moved to {Backup} and an empty vault is used.", backup ?? "(not moved)");
        if (backup is null && File.Exists(VaultFilePath))
        {
            // Never overwrite bytes we could not set aside.
            throw new IOException("The signature vault is unreadable and could not be set aside.", ex);
        }

        return new VaultFileDto();
    }

    private async Task SaveVaultAsync(VaultFileDto doc, CancellationToken ct, bool pruneTombstones = true)
    {
        if (pruneTombstones)
        {
            var cutoff = time.GetUtcNow() - options.TombstoneRetention;
            doc.Tombstones.RemoveAll(t => t.DeletedAt < cutoff);
        }

        doc.Format = VaultFileDto.CurrentFormat;
        var json = JsonSerializer.SerializeToUtf8Bytes(doc, VaultJsonContext.Default.VaultFileDto);
        await ProtectedFile.WriteAsync(VaultFilePath, json, VaultEntropy, ct).ConfigureAwait(false);
    }

    private async Task ClearSyncBaseAsync(CancellationToken ct)
    {
        var doc = await LoadVaultAsync(ct).ConfigureAwait(false);
        if (doc.SyncBase.Count > 0)
        {
            doc.SyncBase.Clear();
            await SaveVaultAsync(doc, ct).ConfigureAwait(false);
        }
    }

    private SyncConfigDto? LoadSyncConfig()
    {
        try
        {
            var blob = File.Exists(SyncConfigPath) ? File.ReadAllBytes(SyncConfigPath) : null;
            if (blob is null)
            {
                return null;
            }

            var json = Security.Dpapi.Unprotect(blob, SyncKeyEntropy);
            try
            {
                var config = JsonSerializer.Deserialize(json, VaultJsonContext.Default.SyncConfigDto);
                return config is { Folder.Length: > 0, Salt.Length: SyncFileFormat.SaltSize, MasterKey.Length: SyncFileFormat.KeySize, Iterations: > 0 } ? config : null;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(json);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        {
            logger.LogWarning(ex, "The signature sync settings could not be read; sync is off until it is set up again.");
            return null;
        }
    }

    private DateTimeOffset NextTimestamp(DateTimeOffset previous)
    {
        // Strictly increasing per entry so last-writer-wins never ties with the version being replaced.
        var now = time.GetUtcNow();
        return now > previous ? now : previous.AddTicks(TimeSpan.TicksPerMillisecond);
    }

    private void OnChanged() => Changed?.Invoke(this, EventArgs.Empty);
}
