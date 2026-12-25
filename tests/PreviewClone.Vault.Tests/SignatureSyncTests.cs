using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using PreviewClone.Core.Abstractions.Signatures;
using PreviewClone.Vault.Security;
using PreviewClone.Vault.Tests.TestSupport;

namespace PreviewClone.Vault.Tests;

/// <summary>Encrypted folder sync: file format, key handling, failure modes and the per-signature merge.</summary>
public sealed class SignatureSyncTests : IDisposable
{
    private const string Passphrase = "plum-orbit-lantern-42";
    private readonly TempFolder temp = new();
    private readonly ManualTimeProvider clock = new(Signatures.T0.AddDays(1));
    private readonly string syncFolder;

    public SignatureSyncTests() => syncFolder = temp.Sub("OneDrive");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string SyncFile => Path.Combine(syncFolder, SignatureVault.SyncFileName);

    public void Dispose() => temp.Dispose();

    [Fact]
    public async Task Sync_WithoutConfiguration_ReportsNotConfigured()
    {
        var vault = Machine("A");

        var report = await vault.SyncAsync(Ct);

        Assert.False(vault.IsSyncConfigured);
        Assert.Same(SignatureSyncReport.NotConfigured, report);
        Assert.False(File.Exists(SyncFile));
    }

    [Fact]
    public async Task EncryptDecryptRoundTrip_SecondMachineReceivesEverySignature()
    {
        var a = Machine("A");
        var drawn = Signatures.Drawn("Drawn one");
        var traced = Signatures.Traced("Traced one");
        await a.AddAsync(drawn, Ct);
        await a.AddAsync(traced, Ct);
        await a.ConfigureSyncAsync(syncFolder, Passphrase, Ct);
        Assert.True((await a.SyncAsync(Ct)).Succeeded);

        var b = await ConfiguredMachineAsync("B");
        var changed = 0;
        b.Changed += (_, _) => changed++;
        var report = await b.SyncAsync(Ct);

        Assert.Equal(new SignatureSyncReport(2, 0, 0, 0), report);
        Assert.Equal(1, changed);
        var received = (await b.ListAsync(Ct)).ToDictionary(s => s.Id);
        SignatureVaultTests.AssertSameSignature(drawn, received[drawn.Id]);
        SignatureVaultTests.AssertSameSignature(traced, received[traced.Id]);
        Assert.DoesNotContain("Drawn one", Encoding.UTF8.GetString(await File.ReadAllBytesAsync(SyncFile, Ct)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Header_RecordsKdfParameters_AndEveryWriteUsesAFreshNonce()
    {
        var a = await ConfiguredMachineAsync("A");
        await a.AddAsync(Signatures.Drawn("One"), Ct);
        await a.SyncAsync(Ct);
        var first = await File.ReadAllBytesAsync(SyncFile, Ct);
        var nonces = new HashSet<string>();
        for (var i = 0; i < 3; i++)
        {
            await a.AddAsync(Signatures.Drawn($"More {i}"), Ct);
            await a.SyncAsync(Ct);
            nonces.Add(Convert.ToHexString(File.ReadAllBytes(SyncFile).AsSpan(32, 12)));
        }

        Assert.Equal("PCSIGVLT"u8.ToArray(), first[..8]);
        Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(first.AsSpan(8)));
        Assert.Equal(1, first[10]);
        Assert.Equal(600_000, BinaryPrimitives.ReadInt32LittleEndian(first.AsSpan(12)));
        Assert.Contains(first.AsSpan(16, 16).ToArray(), b => b != 0);
        Assert.Equal(first.AsSpan(16, 16).ToArray(), File.ReadAllBytes(SyncFile).AsSpan(16, 16).ToArray());
        nonces.Add(Convert.ToHexString(first.AsSpan(32, 12)));
        Assert.Equal(4, nonces.Count);
    }

    [Fact]
    public async Task WrongPassphrase_IsRejected_AndLeavesSyncOff()
    {
        var a = await ConfiguredMachineAsync("A");
        await a.AddAsync(Signatures.Drawn("Secret"), Ct);
        await a.SyncAsync(Ct);
        var b = Machine("B");

        await Assert.ThrowsAnyAsync<CryptographicException>(() => b.ConfigureSyncAsync(syncFolder, "not the passphrase", Ct));

        Assert.False(b.IsSyncConfigured);
        Assert.Empty(await b.ListAsync(Ct));
        Assert.Empty(Directory.GetFiles(syncFolder, "*.bak-*"));
    }

    [Fact]
    public async Task TamperedCiphertext_FailsTheGcmTag_AndNothingChanges()
    {
        var a = await ConfiguredMachineAsync("A");
        await a.AddAsync(Signatures.Drawn("Original"), Ct);
        await a.SyncAsync(Ct);
        var b = await ConfiguredMachineAsync("B");
        var bytes = await File.ReadAllBytesAsync(SyncFile, Ct);
        bytes[70] ^= 0x01;
        await File.WriteAllBytesAsync(SyncFile, bytes, Ct);

        var report = await b.SyncAsync(Ct);

        Assert.False(report.Succeeded);
        Assert.Contains("damaged", report.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(await b.ListAsync(Ct));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(SyncFile, Ct));
    }

    [Fact]
    public async Task CachedKey_SurvivesRestart_WithoutStoringThePassphrase()
    {
        var a = await ConfiguredMachineAsync("A");
        await a.AddAsync(Signatures.Drawn("Kept"), Ct);

        var restarted = Machine("A");
        var report = await restarted.SyncAsync(Ct);

        Assert.True(restarted.IsSyncConfigured);
        Assert.Equal(syncFolder, restarted.SyncFolder);
        Assert.True(report.Succeeded);
        var configPath = Path.Combine(temp.Path, "A", "SignatureVault", SignatureVault.SyncConfigFileName);
        var raw = await File.ReadAllBytesAsync(configPath, Ct);
        var plain = Encoding.UTF8.GetString(Dpapi.Unprotect(raw, SignatureVault.SyncKeyEntropy));
        Assert.DoesNotContain(Passphrase, Encoding.UTF8.GetString(raw), StringComparison.Ordinal);
        Assert.DoesNotContain(Passphrase, plain, StringComparison.Ordinal);
        Assert.Contains("masterKey", plain, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Merge_NewSignaturesOnEachSide_EndUpOnBoth()
    {
        var (a, b) = await PairAsync();
        var fromA = Signatures.Drawn("From A");
        var fromB = Signatures.Traced("From B");
        await a.AddAsync(fromA, Ct);
        await b.AddAsync(fromB, Ct);

        await a.SyncAsync(Ct);
        var reportB = await b.SyncAsync(Ct);
        var reportA = await a.SyncAsync(Ct);

        Assert.Equal(1, reportB.Added);
        Assert.Equal(1, reportA.Added);
        Assert.Equal(await IdsAsync(a), await IdsAsync(b));
        Assert.Equal(2, (await IdsAsync(a)).Count);
    }

    [Fact]
    public async Task Merge_BothSidesRenamed_LastWriterWinsWithoutDuplicates()
    {
        var shared = Signatures.Drawn("Shared");
        var (a, b) = await PairAsync(shared);
        clock.Advance(TimeSpan.FromMinutes(1));
        await a.RenameAsync(shared.Id, "Renamed on A", Ct);
        clock.Advance(TimeSpan.FromMinutes(1));
        await b.RenameAsync(shared.Id, "Renamed on B", Ct);

        await a.SyncAsync(Ct);
        var reportB = await b.SyncAsync(Ct);
        await a.SyncAsync(Ct);

        Assert.Equal(1, reportB.Conflicts);
        Assert.Equal("Renamed on B", Assert.Single(await a.ListAsync(Ct)).Name);
        Assert.Equal("Renamed on B", Assert.Single(await b.ListAsync(Ct)).Name);
    }

    [Fact]
    public async Task Merge_BothSidesChangedTheInk_LoserIsKeptAsCopy()
    {
        var shared = Signatures.Drawn("Shared", variant: 0);
        var (a, b) = await PairAsync(shared);
        clock.Advance(TimeSpan.FromMinutes(1));
        await a.AddAsync(Signatures.Drawn("Shared", variant: 1, id: shared.Id) with { ModifiedAt = clock.Now }, Ct);
        clock.Advance(TimeSpan.FromMinutes(1));
        await b.AddAsync(Signatures.Drawn("Shared", variant: 2, id: shared.Id) with { ModifiedAt = clock.Now }, Ct);

        await a.SyncAsync(Ct);
        var reportB = await b.SyncAsync(Ct);
        await a.SyncAsync(Ct);

        Assert.Equal(1, reportB.Conflicts);
        var listA = await a.ListAsync(Ct);
        Assert.Equal(2, listA.Count);
        Assert.Equal(await IdsAsync(a), await IdsAsync(b));
        Assert.Contains(listA, s => s.Id == shared.Id && s.ModifiedAt == clock.Now);
        Assert.Contains(listA, s => s.Id != shared.Id && s.Name == "Shared (conflict copy)");
    }

    [Fact]
    public async Task Merge_DeleteVersusEdit_KeepsTheEditedSignature()
    {
        var shared = Signatures.Drawn("Shared");
        var (a, b) = await PairAsync(shared);
        clock.Advance(TimeSpan.FromMinutes(1));
        await a.DeleteAsync(shared.Id, Ct);
        clock.Advance(TimeSpan.FromMinutes(1));
        await b.RenameAsync(shared.Id, "Still wanted", Ct);

        await a.SyncAsync(Ct);
        var reportB = await b.SyncAsync(Ct);
        var reportA = await a.SyncAsync(Ct);

        Assert.Equal(1, reportB.Conflicts);
        Assert.Equal(1, reportA.Added);
        Assert.Equal("Still wanted", Assert.Single(await a.ListAsync(Ct)).Name);
        Assert.Equal("Still wanted", Assert.Single(await b.ListAsync(Ct)).Name);
    }

    [Fact]
    public async Task Merge_UncontestedDelete_Propagates()
    {
        var shared = Signatures.Drawn("Shared");
        var (a, b) = await PairAsync(shared);
        clock.Advance(TimeSpan.FromMinutes(1));
        await a.DeleteAsync(shared.Id, Ct);

        await a.SyncAsync(Ct);
        var report = await b.SyncAsync(Ct);

        Assert.Equal(new SignatureSyncReport(0, 0, 1, 0), report);
        Assert.Empty(await b.ListAsync(Ct));
    }

    [Fact]
    public async Task ForeignFile_IsReportedAndKept_ThenSetAsideWhenSyncIsSetUpAgain()
    {
        var a = await ConfiguredMachineAsync("A");
        await File.WriteAllTextAsync(SyncFile, "not a vault at all, just some text", Ct);

        var report = await a.SyncAsync(Ct);
        Assert.False(report.Succeeded);
        Assert.Equal("not a vault at all, just some text", await File.ReadAllTextAsync(SyncFile, Ct));

        await a.ConfigureSyncAsync(syncFolder, Passphrase, Ct);
        await a.AddAsync(Signatures.Drawn("After reset"), Ct);
        Assert.True((await a.SyncAsync(Ct)).Succeeded);
        var backup = Assert.Single(Directory.GetFiles(syncFolder, SignatureVault.SyncFileName + ".bak-*"));
        Assert.Equal("not a vault at all, just some text", await File.ReadAllTextAsync(backup, Ct));
    }

    [Fact]
    public async Task FolderWithTheFileOfVersion010_GoesOnUsingIt()
    {
        var a = await ConfiguredMachineAsync("A");
        await a.AddAsync(Signatures.Drawn("From 0.1.0"), Ct);
        Assert.True((await a.SyncAsync(Ct)).Succeeded);
        var first = Path.Combine(syncFolder, "PreviewClone.signatures.vault");
        File.Move(SyncFile, first);

        var b = await ConfiguredMachineAsync("B");
        await b.SyncAsync(Ct);
        await b.AddAsync(Signatures.Drawn("From now"), Ct);
        Assert.True((await b.SyncAsync(Ct)).Succeeded);
        await a.SyncAsync(Ct);

        Assert.Equal(["From 0.1.0", "From now"], (await a.ListAsync(Ct)).Select(s => s.Name).Order());
        Assert.Equal([first], Directory.GetFiles(syncFolder));
    }

    [Fact]
    public async Task ConfigureWithNull_TurnsSyncOffAndForgetsTheKey()
    {
        var a = await ConfiguredMachineAsync("A");

        await a.ConfigureSyncAsync(null, null, Ct);

        Assert.False(a.IsSyncConfigured);
        Assert.False(Machine("A").IsSyncConfigured);
        Assert.Same(SignatureSyncReport.NotConfigured, await a.SyncAsync(Ct));
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => a.ConfigureSyncAsync(Path.Combine(temp.Path, "missing"), Passphrase, Ct));
    }

    private SignatureVault Machine(string name) => new(new VaultStorageOptions(Path.Combine(temp.Path, name)), clock);

    private async Task<SignatureVault> ConfiguredMachineAsync(string name)
    {
        var vault = Machine(name);
        await vault.ConfigureSyncAsync(syncFolder, Passphrase, Ct);
        return vault;
    }

    private async Task<(SignatureVault A, SignatureVault B)> PairAsync(VectorSignature? shared = null)
    {
        var a = await ConfiguredMachineAsync("A");
        if (shared is not null)
        {
            await a.AddAsync(shared, Ct);
        }

        Assert.True((await a.SyncAsync(Ct)).Succeeded);
        var b = await ConfiguredMachineAsync("B");
        Assert.True((await b.SyncAsync(Ct)).Succeeded);
        return (a, b);
    }

    private static async Task<List<Guid>> IdsAsync(SignatureVault vault) => [.. (await vault.ListAsync(Ct)).Select(s => s.Id).Order()];
}
