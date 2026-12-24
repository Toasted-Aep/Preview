using Microsoft.Extensions.DependencyInjection.Extensions;
using PreviewClone.Core.Abstractions.Metadata;
using PreviewClone.Metadata;
using PreviewClone.Metadata.Inspector;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Dependency-injection entry point of the PreviewClone.Metadata library.</summary>
public static class PreviewCloneMetadataServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Layer 5 metadata services: <see cref="IMetadataService"/>, <see cref="IWindowsSearchKeywordService"/>,
    /// the General / More Info / Keywords / Annotations / Crop <see cref="IInspectorSectionProvider"/>s and the
    /// <see cref="InspectorService"/> hub (all singletons).
    /// </summary>
    /// <param name="services">The service collection to add to.</param>
    /// <returns>The same <paramref name="services"/> instance, for chaining.</returns>
    public static IServiceCollection AddPreviewCloneMetadata(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<IMetadataService, MetadataService>();
        services.TryAddSingleton<IWindowsSearchKeywordService, WindowsSearchKeywordService>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IInspectorSectionProvider, GeneralInspectorSectionProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IInspectorSectionProvider, MoreInfoInspectorSectionProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IInspectorSectionProvider, KeywordsInspectorSectionProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IInspectorSectionProvider, AnnotationsInspectorSectionProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IInspectorSectionProvider, CropInspectorSectionProvider>());
        services.TryAddSingleton<InspectorService>();
        return services;
    }
}
