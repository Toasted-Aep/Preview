using Microsoft.Extensions.DependencyInjection;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Scene3D;

namespace PreviewClone.Scene3D.Tests;

public sealed class ServiceCollectionExtensionsTests
{
    [Fact]
    public void AddPreviewCloneScene3D_RegistersOneEngineAsItselfThePortAndADocumentEngine()
    {
        var services = new ServiceCollection();
        var options = new Scene3DEngineOptions { RefineLevel = 2 };
        services.AddSingleton(options);

        var returned = services.AddPreviewCloneScene3D().AddPreviewCloneScene3D();

        Assert.Same(services, returned);
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        var engine = provider.GetRequiredService<Scene3DEngine>();
        Assert.Same(engine, provider.GetRequiredService<IScene3DEngine>());
        Assert.Same(engine, Assert.Single(provider.GetServices<IDocumentEngine>()));
        Assert.Same(options, engine.Options);
    }
}
