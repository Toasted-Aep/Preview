using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Scene3D;

namespace PreviewClone.Core.Tests.M4;

/// <summary>
/// The default members added for in-place restores of 3D scenes: a session that does not implement them cannot be read again
/// from its file, so callers fall back to their previous behaviour (restore as a copy).
/// </summary>
public sealed class SessionReloadDefaultsTests
{
    [Fact]
    public async Task ASessionWithoutReloadSupport_SaysSo_AndRefusesToReload()
    {
        IScene3DSession session = new MinimalSession();

        Assert.False(session.CanReloadFromDisk);
        var ex = await Assert.ThrowsAsync<NotSupportedException>(() => session.ReloadFromDiskAsync(TestContext.Current.CancellationToken));
        Assert.False(string.IsNullOrWhiteSpace(ex.Message));
    }

    private sealed class MinimalSession : IScene3DSession
    {
        public event EventHandler<SceneChange>? Changed
        {
            add { }
            remove { }
        }

        public SceneSnapshot Snapshot => throw new NotSupportedException();

        public double TimeCode => 0;

        public Scene3DEditMode EditPolicy => Scene3DEditMode.EditInPlace;

        public bool IsForked => false;

        public IReadOnlyList<string> Warnings => [];

        public Task<Scene3DEdit> ApplyAsync(Scene3DEdit edit, CancellationToken ct = default) => Task.FromResult(edit);

        public Task RevertAsync(Scene3DEdit appliedEdit, CancellationToken ct = default) => Task.CompletedTask;

        public Task<IReadOnlyList<ScenePrimInfo>> GetPrimChildrenAsync(string primPath, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<ScenePrimProperty>> GetPrimPropertiesAsync(string primPath, CancellationToken ct = default) => throw new NotSupportedException();

        public Task SetTimeAsync(double timeCode, CancellationToken ct = default) => Task.CompletedTask;

        public Task SaveAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task SaveAsAsync(string path, UsdSaveOptions options, CancellationToken ct = default) => Task.CompletedTask;

        public Task ExportUsdAsync(string path, UsdExportOptions options, CancellationToken ct = default) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
