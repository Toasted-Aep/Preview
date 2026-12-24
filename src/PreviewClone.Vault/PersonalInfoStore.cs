using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PreviewClone.Core.Abstractions.Forms;
using PreviewClone.Vault.Serialization;
using PreviewClone.Vault.Storage;

namespace PreviewClone.Vault;

/// <summary>
/// The AutoFill personal-information profile (M3-DESIGN §6): <c>%AppData%\PreviewClone\PersonalInfo\profile.bin</c>, JSON
/// protected with DPAPI (CurrentUser) and written atomically. It is never synced. A damaged file is moved aside
/// (<c>profile.bin.corrupt-…</c>) and an empty profile is returned.
/// </summary>
public sealed class PersonalInfoStore : IPersonalInfoStore
{
    /// <summary>The profile file name.</summary>
    public const string FileName = "profile.bin";

    internal static readonly byte[] Entropy = Encoding.UTF8.GetBytes("PreviewClone.PersonalInfo.v1");
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly ILogger logger;
    private readonly TimeProvider time;

    /// <summary>Initializes the store.</summary>
    /// <param name="options">The storage options (default root <c>%AppData%\PreviewClone</c>).</param>
    /// <param name="timeProvider">The clock (used to name backups of damaged files).</param>
    /// <param name="logger">The logger.</param>
    public PersonalInfoStore(VaultStorageOptions? options = null, TimeProvider? timeProvider = null, ILogger<PersonalInfoStore>? logger = null)
    {
        var resolved = options ?? new VaultStorageOptions();
        FilePath = Path.Combine(resolved.PersonalInfoFolder, FileName);
        time = timeProvider ?? TimeProvider.System;
        this.logger = (ILogger?)logger ?? NullLogger.Instance;
    }

    /// <summary>Gets the profile file path.</summary>
    public string FilePath { get; }

    /// <inheritdoc/>
    public async Task<PersonalInfoProfile> LoadAsync(CancellationToken ct = default)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            byte[]? json;
            try
            {
                json = await ProtectedFile.ReadAsync(FilePath, Entropy, ct).ConfigureAwait(false);
            }
            catch (CryptographicException ex)
            {
                return QuarantineAndReset(ex);
            }

            if (json is null)
            {
                return PersonalInfoProfile.Empty;
            }

            try
            {
                var profile = JsonSerializer.Deserialize(json, VaultJsonContext.Default.PersonalInfoFileDto)?.Profile ?? PersonalInfoProfile.Empty;
                return profile.Custom is null ? profile with { Custom = new Dictionary<string, string>() } : profile;
            }
            catch (JsonException ex)
            {
                return QuarantineAndReset(ex);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(json);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <inheritdoc/>
    public async Task SaveAsync(PersonalInfoProfile profile, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var json = JsonSerializer.SerializeToUtf8Bytes(new PersonalInfoFileDto { Profile = profile }, VaultJsonContext.Default.PersonalInfoFileDto);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await ProtectedFile.WriteAsync(FilePath, json, Entropy, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <inheritdoc/>
    public async Task DeleteAsync(CancellationToken ct = default)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!AtomicFile.TryDelete(FilePath))
            {
                throw new IOException($"The personal information file could not be deleted: {FilePath}");
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private PersonalInfoProfile QuarantineAndReset(Exception ex)
    {
        var backup = AtomicFile.MoveAside(FilePath, "corrupt", time.GetUtcNow());
        logger.LogError(ex, "The personal information file could not be read; it was moved to {Backup} and an empty profile is used.", backup ?? "(not moved)");
        if (backup is null && File.Exists(FilePath))
        {
            // Never let a later save overwrite bytes we could not set aside (same rule as the signature vault).
            throw new IOException("The personal information file is unreadable and could not be set aside.", ex);
        }

        return PersonalInfoProfile.Empty;
    }
}
