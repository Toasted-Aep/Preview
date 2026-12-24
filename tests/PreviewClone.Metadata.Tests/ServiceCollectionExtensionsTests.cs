using Microsoft.Extensions.DependencyInjection;
using PreviewClone.Core.Abstractions.Metadata;
using PreviewClone.Metadata.Inspector;

namespace PreviewClone.Metadata.Tests;

public sealed class ServiceCollectionExtensionsTests
{
    [Fact]
    public void AddPreviewCloneMetadata_RegistersServicesProvidersAndHubOnce()
    {
        var services = new ServiceCollection();

        Assert.Same(services, services.AddPreviewCloneMetadata().AddPreviewCloneMetadata());
        using var provider = services.BuildServiceProvider();

        Assert.IsType<MetadataService>(provider.GetRequiredService<IMetadataService>());
        Assert.IsType<WindowsSearchKeywordService>(provider.GetRequiredService<IWindowsSearchKeywordService>());
        Assert.Equal(
            [InspectorTab.General, InspectorTab.MoreInfo, InspectorTab.Keywords, InspectorTab.Annotations, InspectorTab.Crop],
            provider.GetServices<IInspectorSectionProvider>().Select(p => p.Tab));
        Assert.Equal(5, provider.GetRequiredService<InspectorService>().Providers.Count);
        Assert.Throws<ArgumentNullException>(() => PreviewCloneMetadataServiceCollectionExtensions.AddPreviewCloneMetadata(null!));
    }
}
