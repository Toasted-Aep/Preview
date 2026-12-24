using Microsoft.Extensions.DependencyInjection;

namespace PreviewClone.Pdf.Tests;

public sealed class ServiceCollectionExtensionsTests
{
    [Fact]
    public void AddPreviewClonePdf_ReturnsSameCollectionForChaining()
    {
        var services = new ServiceCollection();

        var result = services.AddPreviewClonePdf();

        Assert.Same(services, result);
    }

    [Fact]
    public void AddPreviewClonePdf_RejectsNullCollection()
    {
        Assert.Throws<ArgumentNullException>(() => PreviewClonePdfServiceCollectionExtensions.AddPreviewClonePdf(null!));
    }
}
