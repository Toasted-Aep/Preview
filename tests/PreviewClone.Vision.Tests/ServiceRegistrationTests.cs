using Microsoft.Extensions.DependencyInjection;
using PreviewClone.Core.Abstractions.Vision;

namespace PreviewClone.Vision.Tests;

/// <summary>Smoke tests of the Vision DI entry point.</summary>
public sealed class ServiceRegistrationTests
{
    [Fact]
    public async Task AddPreviewCloneVision_RegistersAVisionServiceThatNeverThrowsForReadiness()
    {
        using var provider = new ServiceCollection().AddPreviewCloneVision().AddPreviewCloneVision().BuildServiceProvider(validateScopes: true);

        var vision = provider.GetRequiredService<IVisionService>();
        var readiness = await vision.GetReadinessAsync(VisionCapability.TextRecognition, TestContext.Current.CancellationToken);

        Assert.Equal(VisionCapability.TextRecognition, readiness.Capability);
        Assert.Single(provider.GetServices<IVisionService>());
    }
}
