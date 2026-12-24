using Microsoft.Extensions.DependencyInjection;
using PreviewClone.Core.Abstractions.Rendering;

namespace PreviewClone.Rendering.Tests;

public sealed class ServiceCollectionExtensionsTests
{
    [Fact]
    public void AddPreviewCloneRendering_RegistersSingletonDeviceProviderAndRendererFactory()
    {
        var services = new ServiceCollection();

        var result = services.AddPreviewCloneRendering();

        Assert.Same(services, result);
        foreach (var type in new[] { typeof(IGpuDeviceProvider), typeof(D3D12DeviceProvider), typeof(ICanvasRendererFactory), typeof(DxgiOutputLocator) })
        {
            var descriptor = Assert.Single(services, d => d.ServiceType == type);
            Assert.Equal(ServiceLifetime.Singleton, descriptor.Lifetime);
        }
    }

    [Fact]
    public void AddPreviewCloneRendering_KeepsCallerSuppliedOptions()
    {
        var options = new D3D12DeviceOptions { ForceWarp = true };
        var services = new ServiceCollection().AddSingleton(options);

        services.AddPreviewCloneRendering();

        Assert.Same(options, Assert.Single(services, d => d.ServiceType == typeof(D3D12DeviceOptions)).ImplementationInstance);
        Assert.Throws<ArgumentNullException>(() => PreviewCloneRenderingServiceCollectionExtensions.AddPreviewCloneRendering(null!));
    }
}
