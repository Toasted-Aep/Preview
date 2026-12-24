using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Scene3D;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Dependency-injection entry point of the PreviewClone.Scene3D library (Milestone 4 managed scene layer).</summary>
public static class PreviewCloneScene3DServiceCollectionExtensions
{
    /// <summary>
    /// Registers the managed 3D scene layer (M4-DESIGN §4): <see cref="Scene3DEngine"/> as itself, as
    /// <see cref="IScene3DEngine"/> and as an <see cref="IDocumentEngine"/> (so USD/USDZ/PLY/STL/glTF/VDB files route to it),
    /// with <see cref="Scene3DEngineOptions.Default"/> unless options were registered first. The version store is optional.
    /// Safe to call more than once.
    /// </summary>
    /// <param name="services">The service collection to add to.</param>
    /// <returns>The same <paramref name="services"/> instance, for chaining.</returns>
    public static IServiceCollection AddPreviewCloneScene3D(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (services.Any(static d => d.ServiceType == typeof(Scene3DEngine)))
        {
            return services;
        }

        services.TryAddSingleton(Scene3DEngineOptions.Default);
        services.AddSingleton(static sp => new Scene3DEngine(
            sp.GetRequiredService<Scene3DEngineOptions>(),
            sp.GetService<IVersionStore>(),
            sp.GetService<ILogger<Scene3DEngine>>()));
        services.TryAddSingleton<IScene3DEngine>(static sp => sp.GetRequiredService<Scene3DEngine>());
        services.AddSingleton<IDocumentEngine>(static sp => sp.GetRequiredService<Scene3DEngine>());

        // 3D export (M4-DESIGN §9): renderer, codecs and PDF factory are optional (targets report why they are unavailable).
        services.TryAddSingleton(PreviewClone.Scene3D.Export.Scene3DExportServiceOptions.Default);
        services.TryAddSingleton<IScene3DExportService>(static sp => new PreviewClone.Scene3D.Export.Scene3DExportService(
            sp.GetService<IScene3DRendererFactory>(),
            sp.GetService<PreviewClone.Core.Abstractions.Imaging.IImageCodecRegistry>(),
            sp.GetService<PreviewClone.Core.Abstractions.Pdf.IPdfDocumentFactory>(),
            sp.GetService<IScene3DEngine>(),
            sp.GetService<PreviewClone.Scene3D.Export.Scene3DExportServiceOptions>(),
            sp.GetService<ILogger<PreviewClone.Scene3D.Export.Scene3DExportService>>()));
        return services;
    }
}
