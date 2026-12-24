using Microsoft.Extensions.DependencyInjection;
using PreviewClone.Core.Abstractions.Persistence;

namespace PreviewClone.Versioning.Tests;

/// <summary>The Versioning DI entry point.</summary>
public sealed class ServiceRegistrationTests : IDisposable
{
    private readonly TestDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task AddPreviewCloneVersioning_RegistersTheEngine_AndDecoratesPersistenceOnce()
    {
        var inner = new FakePersistenceService();
        var services = new ServiceCollection()
            .AddSingleton<IDocumentPersistenceService>(inner)
            .AddSingleton(new VersionStoreOptions { RootDirectory = _dir.StoreRoot })
            .AddSingleton<TimeProvider>(new FakeTimeProvider());

        services.AddPreviewCloneVersioning().AddPreviewCloneVersioning();
        await using var provider = services.BuildServiceProvider(validateScopes: true);

        var persistence = Assert.IsType<VersioningPersistenceService>(provider.GetRequiredService<IDocumentPersistenceService>());
        Assert.Same(inner, persistence.Inner);
        Assert.Single(provider.GetServices<IDocumentPersistenceService>());
        Assert.Single(provider.GetServices<IVersionTracker>());
        Assert.IsType<NtfsFileIdentityService>(provider.GetRequiredService<IFileIdentityService>());
        var store = Assert.IsType<SqliteVersionStore>(provider.GetRequiredService<IVersionStore>());
        Assert.Equal(Path.GetFullPath(_dir.StoreRoot), Path.GetFullPath(store.RootDirectory));
        var tracker = Assert.IsType<VersionTracker>(provider.GetRequiredService<IVersionTracker>());
        Assert.Same(store, tracker.Store);
        Assert.IsType<AutoSaveCoordinator>(provider.GetRequiredService<IAutoSaveCoordinator>());
        Assert.NotNull(provider.GetRequiredService<VersionRestoreService>());
    }

    [Fact]
    public async Task WithoutPersistence_SavesAreNotDecorated_AndAutoSaveExplainsWhatIsMissing()
    {
        var services = new ServiceCollection().AddSingleton(new VersionStoreOptions { RootDirectory = _dir.StoreRoot });

        services.AddPreviewCloneVersioning();
        await using var provider = services.BuildServiceProvider(validateScopes: true);

        Assert.Null(provider.GetService<IDocumentPersistenceService>());
        Assert.NotNull(provider.GetRequiredService<IVersionTracker>());
        Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<IAutoSaveCoordinator>());
    }
}
