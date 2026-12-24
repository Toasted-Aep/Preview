using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Rendering;
using PreviewClone.Rendering3D;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Dependency-injection entry point of the PreviewClone.Rendering3D library (Milestone 4 3D renderers).</summary>
public static class PreviewCloneRendering3DServiceCollectionExtensions
{
    /// <summary>
    /// Registers the 3D renderer factory (<see cref="IScene3DRendererFactory"/> → <see cref="D3D12Scene3DRendererFactory"/>) on
    /// the shared device of <c>AddPreviewCloneRendering()</c> (added here when missing). Material textures are decoded with the
    /// registered <see cref="IImageCodecRegistry"/> when there is one; Storm availability comes from the registered
    /// <see cref="IScene3DEngine"/>. No GPU object is created until a renderer draws. Safe to call more than once.
    /// </summary>
    /// <param name="services">The service collection to add to.</param>
    /// <returns>The same <paramref name="services"/> instance, for chaining.</returns>
    public static IServiceCollection AddPreviewCloneRendering3D(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddPreviewCloneRendering();
        services.TryAddSingleton(static sp => new D3D12Scene3DRendererFactory(
            sp.GetRequiredService<D3D12DeviceProvider>(),
            sp.GetService<IImageCodecRegistry>(),
            () => sp.GetService<IScene3DEngine>(),
            sp.GetService<ILoggerFactory>()));
        services.TryAddSingleton<IScene3DRendererFactory>(static sp => sp.GetRequiredService<D3D12Scene3DRendererFactory>());
        return services;
    }
}
