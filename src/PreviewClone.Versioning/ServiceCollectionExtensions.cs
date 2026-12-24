using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Versioning;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Dependency-injection entry point of the PreviewClone.Versioning library (Milestone 3).</summary>
public static class PreviewCloneVersioningServiceCollectionExtensions
{
    /// <summary>
    /// Registers the local Version Store (M3-DESIGN §8), all with <c>TryAdd</c> so earlier registrations win:
    /// <see cref="NtfsFileIdentityService"/> as <see cref="IFileIdentityService"/>; <see cref="SqliteVersionStore"/> as
    /// <see cref="IVersionStore"/> (root from a registered <see cref="VersionStoreOptions"/>, default
    /// <c>%LocalAppData%\PreviewClone\Versions</c>); <see cref="VersionTracker"/> as <see cref="IVersionTracker"/> (options from a
    /// registered <see cref="VersionTrackerOptions"/>); <see cref="AutoSaveCoordinator"/> as <see cref="IAutoSaveCoordinator"/>;
    /// <see cref="VersionRestoreService"/>. A registered <see cref="TimeProvider"/> is used as the clock.
    /// <para>
    /// The <see cref="IDocumentPersistenceService"/> registered <b>before</b> this call (the Export layer's) is replaced by the
    /// <see cref="VersioningPersistenceService"/> decorator with the same lifetime, so every Save / Save As takes the pre-save
    /// and Last Saved snapshots. Calling this method again does not decorate twice.
    /// </para>
    /// </summary>
    /// <param name="services">The service collection to add to.</param>
    /// <returns>The same <paramref name="services"/> instance, for chaining.</returns>
    public static IServiceCollection AddPreviewCloneVersioning(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<IFileIdentityService>(sp => new NtfsFileIdentityService(sp.GetService<ILogger<NtfsFileIdentityService>>()));
        services.TryAddSingleton(sp => new SqliteVersionStore(
            sp.GetService<VersionStoreOptions>(),
            sp.GetRequiredService<IFileIdentityService>(),
            sp.GetService<TimeProvider>(),
            sp.GetService<ILogger<SqliteVersionStore>>()));
        services.TryAddSingleton<IVersionStore>(sp => sp.GetRequiredService<SqliteVersionStore>());
        services.TryAddSingleton(sp => new VersionTracker(
            sp.GetRequiredService<IVersionStore>(),
            sp.GetRequiredService<IFileIdentityService>(),
            sp.GetService<VersionTrackerOptions>(),
            sp.GetService<TimeProvider>(),
            sp.GetService<ILogger<VersionTracker>>()));
        services.TryAddSingleton<IVersionTracker>(sp => sp.GetRequiredService<VersionTracker>());
        services.TryAddSingleton<IAutoSaveCoordinator>(sp => new AutoSaveCoordinator(
            sp.GetService<IDocumentPersistenceService>()
                ?? throw new InvalidOperationException("Auto-Save needs an IDocumentPersistenceService (AddPreviewCloneExport())."),
            sp.GetRequiredService<IVersionTracker>(),
            sp.GetService<IVersionStore>(),
            sp.GetService<TimeProvider>(),
            sp.GetService<ILogger<AutoSaveCoordinator>>()));
        services.TryAddSingleton(sp => new VersionRestoreService(
            sp.GetRequiredService<IVersionStore>(),
            sp.GetRequiredService<IVersionTracker>(),
            sp.GetRequiredService<IFileIdentityService>(),
            sp.GetService<IDocumentPersistenceService>(),
            sp.GetService<TimeProvider>(),
            sp.GetService<ILogger<VersionRestoreService>>()));
        DecoratePersistence(services);
        return services;
    }

    private static void DecoratePersistence(IServiceCollection services)
    {
        if (services.Any(d => d.ServiceType == typeof(PersistenceDecorationMarker)))
        {
            return;
        }

        var index = -1;
        for (var i = services.Count - 1; i >= 0; i--)
        {
            if (services[i].ServiceType == typeof(IDocumentPersistenceService) && !services[i].IsKeyedService)
            {
                index = i;
                break;
            }
        }

        if (index < 0)
        {
            return; // Nothing to decorate (persistence registered later or not at all): saves are then not versioned.
        }

        var original = services[index];
        Func<IServiceProvider, IDocumentPersistenceService> inner = original switch
        {
            { ImplementationInstance: IDocumentPersistenceService instance } => _ => instance,
            { ImplementationFactory: { } factory } => sp => (IDocumentPersistenceService)factory(sp),
            { ImplementationType: { } type } => sp => (IDocumentPersistenceService)ActivatorUtilities.CreateInstance(sp, type),
            _ => throw new InvalidOperationException("The IDocumentPersistenceService registration cannot be decorated."),
        };
        services[index] = ServiceDescriptor.Describe(
            typeof(IDocumentPersistenceService),
            sp => new VersioningPersistenceService(inner(sp), sp.GetRequiredService<IVersionTracker>(), sp.GetService<Microsoft.Extensions.Logging.ILogger<VersioningPersistenceService>>()),
            original.Lifetime);
        services.AddSingleton<PersistenceDecorationMarker>();
    }

    /// <summary>Marks a collection whose persistence service is already decorated.</summary>
    private sealed class PersistenceDecorationMarker;
}
