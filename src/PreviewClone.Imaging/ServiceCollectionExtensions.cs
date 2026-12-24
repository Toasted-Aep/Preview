using Microsoft.Extensions.DependencyInjection.Extensions;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Commands;
using PreviewClone.Imaging.Codecs;
using PreviewClone.Imaging.Commands;
using PreviewClone.Imaging.Commands.Batch;
using PreviewClone.Imaging.Engine;
using PreviewClone.Imaging.Transforms;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Dependency-injection entry point of the PreviewClone.Imaging library.</summary>
public static class PreviewCloneImagingServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Layer 3 image engine: <see cref="ImageCodecRegistry"/> (as <see cref="IImageCodecRegistry"/>),
    /// <see cref="ImageTransformService"/> (as <see cref="IImageTransformService"/>), <see cref="ImageEngine"/> (as an
    /// <see cref="IDocumentEngine"/>), <see cref="ImageEditService"/>, the Rotate Left/Right and Flip
    /// Horizontal/Vertical batch actions (as <see cref="IBatchableAction"/>) and Core's <see cref="AlphaGuardrail"/>
    /// unless another <see cref="IAlphaGuardrail"/> is registered, plus Core's <see cref="CpuImageAdjustmentProcessor"/> as the
    /// fallback <see cref="IImageAdjustmentProcessor"/> (Rendering swaps in the GPU processor). <see cref="ImageEngine"/> requires an
    /// <c>IOverlaySceneGraphFactory</c> (registered by the Overlay layer). Calling this more than once is harmless.
    /// </summary>
    /// <param name="services">The service collection to add to.</param>
    /// <returns>The same <paramref name="services"/> instance, for chaining.</returns>
    public static IServiceCollection AddPreviewCloneImaging(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (services.Any(d => d.ServiceType == typeof(ImageCodecRegistry)))
        {
            return services;
        }

        services.AddSingleton<ImageCodecRegistry>();
        services.TryAddSingleton<IImageCodecRegistry>(sp => sp.GetRequiredService<ImageCodecRegistry>());
        services.TryAddSingleton<IImageTransformService, ImageTransformService>();
        services.TryAddSingleton<IAlphaGuardrail>(sp => new AlphaGuardrail(sp.GetService<IImageCodecRegistry>()));
        services.TryAddSingleton<ImageEditService>();

        // M2: Core's CPU reference is the Adjust Color fallback; Rendering replaces it with the GPU processor when registered.
        services.TryAddSingleton<IImageAdjustmentProcessor, CpuImageAdjustmentProcessor>();

        services.AddSingleton<ImageEngine>();
        services.AddSingleton<IDocumentEngine>(sp => sp.GetRequiredService<ImageEngine>());

        services.AddSingleton<IBatchableAction>(sp => new RotateImageBatchAction(-1, sp.GetRequiredService<IImageTransformService>()));
        services.AddSingleton<IBatchableAction>(sp => new RotateImageBatchAction(1, sp.GetRequiredService<IImageTransformService>()));
        services.AddSingleton<IBatchableAction>(sp => new FlipImageBatchAction(FlipAxis.Horizontal, sp.GetRequiredService<IImageTransformService>()));
        services.AddSingleton<IBatchableAction>(sp => new FlipImageBatchAction(FlipAxis.Vertical, sp.GetRequiredService<IImageTransformService>()));
        return services;
    }
}
