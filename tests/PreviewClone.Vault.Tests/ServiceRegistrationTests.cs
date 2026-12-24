using Microsoft.Extensions.DependencyInjection;
using PreviewClone.Core.Abstractions.Forms;
using PreviewClone.Core.Abstractions.Signatures;
using PreviewClone.Vault.Tests.TestSupport;

namespace PreviewClone.Vault.Tests;

/// <summary>Smoke tests of the Vault DI entry point.</summary>
public sealed class ServiceRegistrationTests
{
    [Fact]
    public void AddPreviewCloneVault_RegistersTheThreePorts_AndKeepsEarlierOptions()
    {
        using var temp = new TempFolder();
        var services = new ServiceCollection();
        services.AddSingleton(new VaultStorageOptions(temp.Path));

        var returned = services.AddPreviewCloneVault();
        using var provider = returned.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

        Assert.Same(services, returned);
        var vault = Assert.IsType<SignatureVault>(provider.GetRequiredService<ISignatureVault>());
        Assert.StartsWith(temp.Path, vault.VaultFilePath, StringComparison.OrdinalIgnoreCase);
        Assert.IsType<SignatureCapture>(provider.GetRequiredService<ISignatureCapture>());
        var store = Assert.IsType<PersonalInfoStore>(provider.GetRequiredService<IPersonalInfoStore>());
        Assert.StartsWith(temp.Path, store.FilePath, StringComparison.OrdinalIgnoreCase);
        Assert.Same(vault, provider.GetRequiredService<ISignatureVault>());
        Assert.Throws<ArgumentNullException>(() => PreviewCloneVaultServiceCollectionExtensions.AddPreviewCloneVault(null!));
    }
}
