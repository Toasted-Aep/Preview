using Microsoft.Extensions.DependencyInjection;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Overlay;
using PreviewClone.Core.Commands;
using PreviewClone.Imaging.Codecs;
using PreviewClone.Imaging.Commands;
using PreviewClone.Imaging.Engine;
using PreviewClone.Imaging.Tests.TestSupport;
using PreviewClone.Imaging.Transforms;

namespace PreviewClone.Imaging.Tests;

public sealed class ServiceCollectionExtensionsTests
{
    [Fact]
    public void AddPreviewCloneImaging_ReturnsSameCollectionForChaining()
    {
        var services = new ServiceCollection();

        var result = services.AddPreviewCloneImaging();

        Assert.Same(services, result);
    }

    [Fact]
    public void AddPreviewCloneImaging_RejectsNullCollection()
    {
        Assert.Throws<ArgumentNullException>(() => PreviewCloneImagingServiceCollectionExtensions.AddPreviewCloneImaging(null!));
    }

    [Fact]
    public void AddPreviewCloneImaging_RegistersEngineServicesBatchActionsAndGuardrail_Once()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IOverlaySceneGraphFactory, FakeOverlayFactory>();

        services.AddPreviewCloneImaging().AddPreviewCloneImaging();
        using var provider = services.BuildServiceProvider();

        var registry = provider.GetRequiredService<IImageCodecRegistry>();
        Assert.IsType<ImageCodecRegistry>(registry);
        Assert.Same(registry, provider.GetRequiredService<ImageCodecRegistry>());
        Assert.IsType<ImageTransformService>(provider.GetRequiredService<IImageTransformService>());
        Assert.IsType<AlphaGuardrail>(provider.GetRequiredService<IAlphaGuardrail>());
        Assert.NotNull(provider.GetRequiredService<ImageEditService>());
        Assert.IsType<CpuImageAdjustmentProcessor>(provider.GetRequiredService<IImageAdjustmentProcessor>());
        Assert.Single(services, d => d.ServiceType == typeof(IImageAdjustmentProcessor));
        var engine = Assert.Single(provider.GetServices<IDocumentEngine>());
        Assert.IsType<ImageEngine>(engine);
        var actions = provider.GetServices<IBatchableAction>().Select(a => a.Name).ToArray();
        Assert.Equal(new[] { "Rotate Left", "Rotate Right", "Flip Horizontal", "Flip Vertical" }, actions);
    }

    [Fact]
    public void AddPreviewCloneImaging_KeepsAnExistingGuardrail()
    {
        var custom = new AlphaGuardrail();
        var services = new ServiceCollection();
        services.AddSingleton<IAlphaGuardrail>(custom);

        services.AddPreviewCloneImaging();
        using var provider = services.BuildServiceProvider();

        Assert.Same(custom, provider.GetRequiredService<IAlphaGuardrail>());
    }
}
