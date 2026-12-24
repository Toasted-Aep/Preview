using Microsoft.Extensions.DependencyInjection;
using PreviewClone.Core.Abstractions.Overlay;
using PreviewClone.Core.Documents;
using PreviewClone.Overlay.Geometry;
using PreviewClone.Overlay.Serialization;
using PreviewClone.Overlay.Sketch;

namespace PreviewClone.Overlay.Tests;

public sealed class ServiceCollectionExtensionsTests
{
    [Fact]
    public void AddPreviewCloneOverlay_ReturnsSameCollectionForChaining()
    {
        var services = new ServiceCollection();

        var result = services.AddPreviewCloneOverlay();

        Assert.Same(services, result);
    }

    [Fact]
    public void AddPreviewCloneOverlay_RejectsNullCollection()
    {
        Assert.Throws<ArgumentNullException>(() => PreviewCloneOverlayServiceCollectionExtensions.AddPreviewCloneOverlay(null!));
    }

    [Fact]
    public void AddPreviewCloneOverlay_ReplacesFallbackFactoryAndRegistersSharedServices()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IOverlaySceneGraphFactory, FallbackFactory>();

        services.AddPreviewCloneOverlay();
        services.AddPreviewCloneOverlay();

        var factory = Assert.Single(services, d => d.ServiceType == typeof(IOverlaySceneGraphFactory));
        Assert.NotNull(factory.ImplementationFactory);
        Assert.Single(services, d => d.ServiceType == typeof(AnnotationRecordConverter));
        Assert.Contains(services, d => d.ServiceType == typeof(SketchRecognizer));
        Assert.Contains(services, d => d.ServiceType == typeof(OverlayGeometryBuilder));

        var created = ((IOverlaySceneGraphFactory)factory.ImplementationFactory!(new MinimalProvider())).Create(DocumentKind.Pdf);
        var graph = Assert.IsType<OverlaySceneGraph>(created);
        Assert.True(graph.IsYAxisUp);
    }

    private sealed class FallbackFactory : IOverlaySceneGraphFactory
    {
        public IOverlaySceneGraph Create(DocumentKind kind) => new InMemoryOverlaySceneGraph();
    }

    private sealed class MinimalProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType == typeof(AnnotationRecordConverter) ? AnnotationRecordConverter.Default : null;
    }
}
