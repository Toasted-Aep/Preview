using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using PreviewClone.Core.Abstractions.Preferences;
using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Vision;
using PreviewClone.Vision.Models;
using PreviewClone.Vision.Onnx;
using PreviewClone.Vision.TextLayers;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>DI registration of the Milestone 3 Vision Service.</summary>
public static class PreviewCloneVisionServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Vision layer: <see cref="VisionOptions"/> (unless already registered), the embedded/override
    /// <see cref="ModelCatalog"/>, <see cref="ModelManager"/> (also as <see cref="IModelManager"/>), the shared
    /// <see cref="OnnxRunner"/>, <see cref="VisionService"/> as <see cref="IVisionService"/> (replacing a
    /// <see cref="NullVisionService"/> registered earlier) and <see cref="TextLayerProvider"/> as <see cref="ITextLayerProvider"/>.
    /// Optional dependencies (<see cref="IPreferencesStore"/>, <see cref="IGpuDeviceProvider"/>, loggers) are used when present;
    /// the GPU device provider is resolved lazily, only when the first DirectML session is created. Idempotent.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection AddPreviewCloneVision(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(new VisionOptions());
        services.TryAddSingleton(sp => ModelCatalog.Load(sp.GetRequiredService<VisionOptions>()));
        services.TryAddSingleton(sp => new ModelManager(
            sp.GetRequiredService<ModelCatalog>(),
            sp.GetRequiredService<VisionOptions>(),
            sp.GetService<IPreferencesStore>(),
            sp.GetService<ILogger<ModelManager>>()));
        services.TryAddSingleton<IModelManager>(sp => sp.GetRequiredService<ModelManager>());
        services.TryAddSingleton(sp => new OnnxRunner(
            sp.GetRequiredService<VisionOptions>(),
            () => sp.GetService<IGpuDeviceProvider>(),
            sp.GetService<ILogger<OnnxRunner>>()));
        services.TryAddSingleton(sp => new VisionService(
            sp.GetRequiredService<VisionOptions>(),
            sp.GetRequiredService<ModelManager>(),
            sp.GetRequiredService<OnnxRunner>(),
            sp.GetService<IPreferencesStore>(),
            sp.GetService<ILogger<VisionService>>()));

        for (var i = services.Count - 1; i >= 0; i--)
        {
            var d = services[i];
            if (d.ServiceType == typeof(IVisionService) && (d.ImplementationInstance is NullVisionService || d.ImplementationType == typeof(NullVisionService)))
            {
                services.RemoveAt(i);
            }
        }

        services.TryAddSingleton<IVisionService>(sp => sp.GetRequiredService<VisionService>());
        services.TryAddSingleton<ITextLayerProvider>(sp => new TextLayerProvider(
            sp.GetRequiredService<IVisionService>(),
            sp.GetService<IPreferencesStore>(),
            sp.GetService<ILogger<TextLayerProvider>>()));
        return services;
    }
}
