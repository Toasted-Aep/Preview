using Microsoft.Extensions.DependencyInjection.Extensions;
using PreviewClone.Core.Abstractions.Forms;
using PreviewClone.Core.Abstractions.Signatures;
using PreviewClone.Vault;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Dependency-injection entry point of the PreviewClone.Vault library (Milestone 3).</summary>
public static class PreviewCloneVaultServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Signature Vault (<see cref="ISignatureVault"/> → <see cref="SignatureVault"/>), signature capture
    /// (<see cref="ISignatureCapture"/> → <see cref="SignatureCapture"/>) and the personal-info store
    /// (<see cref="IPersonalInfoStore"/> → <see cref="PersonalInfoStore"/>) as singletons, plus default
    /// <see cref="VaultStorageOptions"/> (<c>%AppData%\PreviewClone</c>) and <see cref="TimeProvider.System"/>. Uses
    /// <c>TryAdd*</c>, so registrations made earlier (tests, a different root) win.
    /// </summary>
    /// <param name="services">The service collection to add to.</param>
    /// <returns>The same <paramref name="services"/> instance, for chaining.</returns>
    public static IServiceCollection AddPreviewCloneVault(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(_ => new VaultStorageOptions());
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<ISignatureVault, SignatureVault>();
        services.TryAddSingleton<ISignatureCapture, SignatureCapture>();
        services.TryAddSingleton<IPersonalInfoStore, PersonalInfoStore>();
        return services;
    }
}
