using Microsoft.Extensions.DependencyInjection;
using PreviewClone.Core.Abstractions.Export;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.Documents;

namespace PreviewClone.Export.Tests;

public sealed class ServiceCollectionExtensionsTests
{
    [Fact]
    public void AddPreviewCloneExport_ResolvesServicesWithOrWithoutEnginePorts()
    {
        var services = new ServiceCollection();
        Assert.Same(services, services.AddPreviewCloneExport());

        using (var bare = services.BuildServiceProvider())
        {
            Assert.Empty(bare.GetRequiredService<IExportService>().GetFormats(DocumentKind.Image, includeExtended: true));
            Assert.IsType<DocumentPersistenceService>(bare.GetRequiredService<IDocumentPersistenceService>());
            Assert.Same(bare.GetRequiredService<ExportService>(), bare.GetRequiredService<IExportService>());
        }

        services.AddSingleton<IImageCodecRegistry>(TestDocs.Codecs());
        using var wired = services.BuildServiceProvider();
        Assert.Contains(wired.GetRequiredService<IExportService>().GetFormats(DocumentKind.Image, false), f => f.Id == "png");
    }

    [Fact]
    public void AddPreviewCloneExport_RejectsNullCollection()
    {
        Assert.Throws<ArgumentNullException>(() => PreviewCloneExportServiceCollectionExtensions.AddPreviewCloneExport(null!));
    }
}
