using System.Text;
using PreviewClone.Core.Abstractions.Forms;
using PreviewClone.Vault.Security;
using PreviewClone.Vault.Tests.TestSupport;

namespace PreviewClone.Vault.Tests;

/// <summary>The DPAPI-protected AutoFill profile.</summary>
public sealed class PersonalInfoStoreTests : IDisposable
{
    private readonly TempFolder temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => temp.Dispose();

    [Fact]
    public async Task SaveAndLoad_RoundTripsEveryField_InAProtectedFile()
    {
        var profile = new PersonalInfoProfile
        {
            GivenName = "Testa",
            MiddleName = "Q.",
            FamilyName = "Examplova",
            Email = "testa@example.test",
            Phone = "+00 555 0100",
            AddressLine1 = "1 Fictional Way",
            AddressLine2 = "Unit 0",
            City = "Nowhere",
            Region = "Imaginary",
            PostalCode = "00000",
            Country = "Testland",
            DateOfBirth = new DateOnly(1990, 2, 28),
            Company = "Placeholder Ltd",
            Custom = new Dictionary<string, string> { ["memberNumber"] = "X-0001" },
        };
        var store = NewStore();

        await store.SaveAsync(profile, Ct);
        var loaded = await NewStore().LoadAsync(Ct);

        Assert.Equal(profile with { Custom = loaded.Custom }, loaded);
        Assert.Equal("X-0001", loaded.GetRawValue("custom:memberNumber"));
        var raw = await File.ReadAllBytesAsync(store.FilePath, Ct);
        Assert.DoesNotContain("Examplova", Encoding.UTF8.GetString(raw), StringComparison.Ordinal);
        Assert.Contains("Examplova", Encoding.UTF8.GetString(Dpapi.Unprotect(raw, PersonalInfoStore.Entropy)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Load_WithoutFile_ReturnsEmpty_AndDeleteRemovesTheProfile()
    {
        var store = NewStore();
        Assert.True((await store.LoadAsync(Ct)).IsEmpty);

        await store.SaveAsync(new PersonalInfoProfile { GivenName = "Temp" }, Ct);
        await store.DeleteAsync(Ct);
        await store.DeleteAsync(Ct);

        Assert.False(File.Exists(store.FilePath));
        Assert.True((await store.LoadAsync(Ct)).IsEmpty);
    }

    [Fact]
    public async Task DamagedFile_IsSetAside_AndAnEmptyProfileIsReturned()
    {
        var store = NewStore();
        Directory.CreateDirectory(Path.GetDirectoryName(store.FilePath)!);
        await File.WriteAllTextAsync(store.FilePath, "garbage", Ct);

        var loaded = await store.LoadAsync(Ct);

        Assert.True(loaded.IsEmpty);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(store.FilePath)!, "profile.bin.corrupt-*"));
    }

    private PersonalInfoStore NewStore() => new(new VaultStorageOptions(temp.Path), new ManualTimeProvider(Signatures.T0));
}
