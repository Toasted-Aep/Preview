using Microsoft.Extensions.DependencyInjection.Extensions;
using PreviewClone.Core.Abstractions.Export;
using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Export;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Dependency-injection entry point of the PreviewClone.Export library.</summary>
public static class PreviewCloneExportServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Layer 6 export bus: <see cref="ExportService"/> as <see cref="IExportService"/> and
    /// <see cref="DocumentPersistenceService"/> as <see cref="IDocumentPersistenceService"/>. Both resolve the engine
    /// ports (codec registry, PDF engine/editor/factory/security, document engines) lazily and treat missing ones as
    /// unavailable features, so registration order relative to the engine libraries does not matter.
    /// </summary>
    /// <param name="services">The service collection to add to.</param>
    /// <returns>The same <paramref name="services"/> instance, for chaining.</returns>
    public static IServiceCollection AddPreviewCloneExport(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<ExportService>();
        services.TryAddSingleton<IExportService>(sp => sp.GetRequiredService<ExportService>());
        services.TryAddSingleton<DocumentPersistenceService>();
        services.TryAddSingleton<IDocumentPersistenceService>(sp => sp.GetRequiredService<DocumentPersistenceService>());
        return services;
    }
}
