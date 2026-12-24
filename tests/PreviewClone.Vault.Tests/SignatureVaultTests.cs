using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PreviewClone.Core.Abstractions.Signatures;
using PreviewClone.Vault.Security;
using PreviewClone.Vault.Serialization;
using PreviewClone.Vault.Tests.TestSupport;

namespace PreviewClone.Vault.Tests;

/// <summary>Local Signature Vault: CRUD, persistence, tombstones, DPAPI protection, atomic writes and recovery.</summary>
public sealed class SignatureVaultTests : IDisposable
{
    private readonly TempFolder temp = new();
    private readonly ManualTimeProvider clock = new(Signatures.T0.AddDays(1));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => temp.Dispose();

    [Fact]
    public async Task AddAndList_PersistAcrossInstances_NewestFirst()
    {
        var older = Signatures.Drawn("Older", createdAt: Signatures.T0);
        var newer = Signatures.Traced("Newer", createdAt: Signatures.T0.AddHours(1));
        await NewVault().AddAsync(older, Ct);
        await NewVault().AddAsync(newer, Ct);

        var listed = await NewVault().ListAsync(Ct);

        Assert.Equal([newer.Id, older.Id], listed.Select(s => s.Id));
    }

    [Fact]
    public async Task Persistence_RoundTripsStrokesOutlinesAndMetadataExactly()
    {
        var drawn = Signatures.Drawn("Drawn") with { ModifiedAt = Signatures.T0.AddMinutes(5) };
        var traced = Signatures.Traced("Traced");
        var vault = NewVault();
        await vault.AddAsync(drawn, Ct);
        await vault.AddAsync(traced, Ct);

        var listed = (await NewVault().ListAsync(Ct)).ToDictionary(s => s.Id);

        AssertSameSignature(drawn, listed[drawn.Id]);
        AssertSameSignature(traced, listed[traced.Id]);
    }

    [Fact]
    public async Task Rename_ChangesNameAndModifiedAt_UnknownIdThrows()
    {
        var vault = NewVault();
        var signature = Signatures.Drawn("Before");
        await vault.AddAsync(signature, Ct);
        clock.Advance(TimeSpan.FromMinutes(3));

        await vault.RenameAsync(signature.Id, "  After ", Ct);

        var renamed = Assert.Single(await NewVault().ListAsync(Ct));
        Assert.Equal("After", renamed.Name);
        Assert.Equal(clock.Now, renamed.ModifiedAt);
        Assert.Equal(signature.CreatedAt, renamed.CreatedAt);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => vault.RenameAsync(Guid.NewGuid(), "x", Ct));
    }

    [Fact]
    public async Task Delete_KeepsTombstone_IsIdempotent_AndAddResurrects()
    {
        var vault = NewVault();
        var signature = Signatures.Drawn("Gone");
        await vault.AddAsync(signature, Ct);
        clock.Advance(TimeSpan.FromMinutes(1));

        await vault.DeleteAsync(signature.Id, Ct);
        await vault.DeleteAsync(signature.Id, Ct);
        await vault.DeleteAsync(Guid.NewGuid(), Ct);

        Assert.Empty(await vault.ListAsync(Ct));
        var tombstone = Assert.Single(ReadVaultFile(vault).Tombstones);
        Assert.Equal(signature.Id, tombstone.Id);
        Assert.Equal(clock.Now, tombstone.DeletedAt);

        await vault.AddAsync(signature, Ct);
        Assert.Single(await vault.ListAsync(Ct));
        Assert.Empty(ReadVaultFile(vault).Tombstones);
    }

    [Fact]
    public async Task Changed_IsRaisedForEveryEffectiveEdit()
    {
        var vault = NewVault();
        var count = 0;
        vault.Changed += (_, _) => count++;
        var signature = Signatures.Drawn("Event");

        await vault.AddAsync(signature, Ct);
        await vault.RenameAsync(signature.Id, "Renamed", Ct);
        await vault.DeleteAsync(signature.Id, Ct);
        await vault.DeleteAsync(signature.Id, Ct);

        Assert.Equal(3, count);
    }

    [Fact]
    public async Task VaultFile_IsDpapiProtectedJson_AndNoTempFilesRemain()
    {
        var vault = NewVault();
        await vault.AddAsync(Signatures.Drawn("Zephyrine Quillfeather"), Ct);

        var raw = await File.ReadAllBytesAsync(vault.VaultFilePath, Ct);
        Assert.DoesNotContain("Zephyrine", Encoding.UTF8.GetString(raw), StringComparison.Ordinal);
        var json = Encoding.UTF8.GetString(Dpapi.Unprotect(raw, SignatureVault.VaultEntropy));
        Assert.Contains("Zephyrine Quillfeather", json, StringComparison.Ordinal);
        Assert.Throws<CryptographicException>(() => Dpapi.Unprotect(raw, "other purpose"u8));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(vault.VaultFilePath)!, "*.tmp"));
    }

    [Fact]
    public async Task CorruptVaultFile_IsSetAside_AndVaultStartsEmpty()
    {
        var vault = NewVault();
        Directory.CreateDirectory(Path.GetDirectoryName(vault.VaultFilePath)!);
        await File.WriteAllBytesAsync(vault.VaultFilePath, [1, 2, 3, 4, 5], Ct);

        Assert.Empty(await vault.ListAsync(Ct));
        await vault.AddAsync(Signatures.Drawn("Fresh"), Ct);

        var backup = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(vault.VaultFilePath)!, "vault.bin.corrupt-*"));
        Assert.Equal([1, 2, 3, 4, 5], await File.ReadAllBytesAsync(backup, Ct));
        Assert.Single(await NewVault().ListAsync(Ct));
    }

    [Fact]
    public async Task TombstonesOlderThanRetention_ArePrunedOnSave()
    {
        var vault = NewVault();
        var old = Signatures.Drawn("Old");
        await vault.AddAsync(old, Ct);
        await vault.DeleteAsync(old.Id, Ct);
        clock.Advance(TimeSpan.FromDays(401));

        await vault.AddAsync(Signatures.Drawn("New"), Ct);

        Assert.Empty(ReadVaultFile(vault).Tombstones);
    }

    internal static void AssertSameSignature(VectorSignature expected, VectorSignature actual)
    {
        Assert.Equal(expected.Id, actual.Id);
        Assert.Equal(expected.Name, actual.Name);
        Assert.Equal(expected.CreatedAt, actual.CreatedAt);
        Assert.Equal(expected.ModifiedAt, actual.ModifiedAt);
        Assert.Equal(expected.Source, actual.Source);
        Assert.Equal(expected.Bounds, actual.Bounds);
        Assert.Equal(expected.Baseline, actual.Baseline);
        Assert.Equal(expected.StrokeWidth, actual.StrokeWidth);
        Assert.Equal(expected.Strokes.Select(s => s.Points.ToArray()), actual.Strokes.Select(s => s.Points.ToArray()));
        Assert.Equal(expected.Outlines.Select(o => o.Segments.ToArray()), actual.Outlines.Select(o => o.Segments.ToArray()));
    }

    private SignatureVault NewVault() => new(new VaultStorageOptions(temp.Path), clock);

    private static VaultFileDto ReadVaultFile(SignatureVault vault)
        => JsonSerializer.Deserialize(Dpapi.Unprotect(File.ReadAllBytes(vault.VaultFilePath), SignatureVault.VaultEntropy), VaultJsonContext.Default.VaultFileDto)!;
}
