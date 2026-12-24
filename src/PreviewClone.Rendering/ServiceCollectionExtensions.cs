using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Rendering;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Dependency-injection entry point of the PreviewClone.Rendering library.</summary>
public static class PreviewCloneRenderingServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Layer 3 shared Direct3D 12 / DXGI GPU pipeline: <see cref="D3D12DeviceProvider"/> as the singleton
    /// <see cref="IGpuDeviceProvider"/> (created lazily on first resolution), <see cref="D3D12CanvasRendererFactory"/> as
    /// <see cref="ICanvasRendererFactory"/>, <see cref="DxgiOutputLocator"/>, <see cref="HdrDisplayService"/> as
    /// <see cref="IHdrDisplayService"/> and <see cref="GpuImageAdjustmentProcessor"/> as <see cref="IImageAdjustmentProcessor"/>.
    /// Register a <see cref="D3D12DeviceOptions"/> or <see cref="D3D12CanvasRendererOptions"/> instance before calling this to
    /// override the defaults.
    /// </summary>
    /// <remarks>
    /// The GPU processor replaces a previously registered <see cref="CpuImageAdjustmentProcessor"/> (by type or instance); any
    /// other caller-supplied processor is kept. When the device or the GPU processor cannot be created at resolution time the
    /// registration resolves to a <see cref="CpuImageAdjustmentProcessor"/>, and the GPU processor itself falls back to the
    /// CPU implementation per call when the GPU fails.
    /// </remarks>
    /// <param name="services">The service collection to add to.</param>
    /// <returns>The same <paramref name="services"/> instance, for chaining.</returns>
    public static IServiceCollection AddPreviewCloneRendering(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(D3D12DeviceOptions.Default);
        services.TryAddSingleton(D3D12CanvasRendererOptions.Default);
        services.TryAddSingleton(static sp => new D3D12DeviceProvider(
            sp.GetService<D3D12DeviceOptions>(),
            sp.GetService<ILogger<D3D12DeviceProvider>>()));
        services.TryAddSingleton<IGpuDeviceProvider>(static sp => sp.GetRequiredService<D3D12DeviceProvider>());
        services.TryAddSingleton(static sp => new D3D12CanvasRendererFactory(
            sp.GetRequiredService<D3D12DeviceProvider>(),
            sp.GetService<D3D12CanvasRendererOptions>(),
            sp.GetService<ILoggerFactory>()));
        services.TryAddSingleton<ICanvasRendererFactory>(static sp => sp.GetRequiredService<D3D12CanvasRendererFactory>());
        services.TryAddSingleton(static sp => new DxgiOutputLocator(sp.GetService<ILogger<DxgiOutputLocator>>()));
        services.TryAddSingleton<IHdrDisplayService>(static sp => new HdrDisplayService(
            sp.GetRequiredService<DxgiOutputLocator>(),
            sp.GetService<ILogger<HdrDisplayService>>()));

        services.RemoveWhere(static d => d.ServiceType == typeof(IImageAdjustmentProcessor) && IsCpuProcessor(d));
        services.TryAddSingleton<IImageAdjustmentProcessor>(static sp => CreateImageAdjustmentProcessor(sp));
        return services;
    }

    private static IImageAdjustmentProcessor CreateImageAdjustmentProcessor(IServiceProvider services)
    {
        try
        {
            return new GpuImageAdjustmentProcessor(
                services.GetRequiredService<D3D12DeviceProvider>(),
                services.GetService<ILogger<GpuImageAdjustmentProcessor>>());
        }
        catch (Exception ex)
        {
            services.GetService<ILoggerFactory>()?.CreateLogger(typeof(GpuImageAdjustmentProcessor))
                .LogWarning(ex, "The GPU image adjustment processor is unavailable; using the CPU implementation.");
            return new CpuImageAdjustmentProcessor();
        }
    }

    private static bool IsCpuProcessor(ServiceDescriptor descriptor)
        => !descriptor.IsKeyedService
           && (descriptor.ImplementationType == typeof(CpuImageAdjustmentProcessor)
               || descriptor.ImplementationInstance is CpuImageAdjustmentProcessor);

    private static void RemoveWhere(this IServiceCollection services, Func<ServiceDescriptor, bool> predicate)
    {
        for (var i = services.Count - 1; i >= 0; i--)
        {
            if (predicate(services[i]))
            {
                services.RemoveAt(i);
            }
        }
    }
}
