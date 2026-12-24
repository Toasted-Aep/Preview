using Microsoft.Extensions.DependencyInjection.Extensions;
using PreviewClone.Core.Abstractions.Overlay;
using PreviewClone.Overlay;
using PreviewClone.Overlay.Geometry;
using PreviewClone.Overlay.Serialization;
using PreviewClone.Overlay.Sketch;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Dependency-injection entry point of the PreviewClone.Overlay library.</summary>
public static class PreviewCloneOverlayServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Layer 4 vector overlay services: <see cref="OverlaySceneGraphFactory"/> as the
    /// <see cref="IOverlaySceneGraphFactory"/> (replacing a fallback registered earlier, for example the App's in-memory
    /// factory), the shared <see cref="AnnotationRecordConverter"/>, <see cref="SketchRecognizer"/> and
    /// <see cref="OverlayGeometryBuilder"/>. Tool controllers are per document and are created by the App with
    /// <c>new ToolController(graph, pages)</c>. Calling this more than once is harmless.
    /// </summary>
    /// <param name="services">The service collection to add to.</param>
    /// <returns>The same <paramref name="services"/> instance, for chaining.</returns>
    public static IServiceCollection AddPreviewCloneOverlay(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(AnnotationRecordConverter.Default);
        services.TryAddSingleton(SketchRecognizer.Default);
        services.TryAddSingleton(OverlayGeometryBuilder.Default);
        services.Replace(ServiceDescriptor.Singleton<IOverlaySceneGraphFactory>(
            sp => new OverlaySceneGraphFactory(sp.GetService<AnnotationRecordConverter>())));
        return services;
    }
}
