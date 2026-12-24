using System.Numerics;
using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.Abstractions.Preferences;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Commands;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Scene3D;
using PreviewClone.Core.Versioning;
using static PreviewClone.Core.Tests.TestSupport;

namespace PreviewClone.Core.Tests.M4;

public sealed class Scene3DEditPolicyTests
{
    [Theory]
    [InlineData(Format3D.Usd, false, true, Scene3DEditMode.EditInPlace)]
    [InlineData(Format3D.Usda, false, true, Scene3DEditMode.EditInPlace)]
    [InlineData(Format3D.Usdc, false, true, Scene3DEditMode.EditInPlace)]
    [InlineData(Format3D.Usdz, false, true, Scene3DEditMode.EditInPlace)]
    [InlineData(Format3D.Usda, true, true, Scene3DEditMode.ForkOnFirstEdit)]
    [InlineData(Format3D.Ply, false, true, Scene3DEditMode.ForkOnFirstEdit)]
    [InlineData(Format3D.Stl, false, true, Scene3DEditMode.ForkOnFirstEdit)]
    [InlineData(Format3D.Vdb, false, true, Scene3DEditMode.ForkOnFirstEdit)]
    [InlineData(Format3D.Gltf, false, true, Scene3DEditMode.ForkOnFirstEdit)]
    [InlineData(Format3D.Usda, false, false, Scene3DEditMode.ViewOnly)]
    [InlineData(Format3D.Ply, false, false, Scene3DEditMode.ViewOnly)]
    public void Decide_FollowsTheSourceFormatLayeringAndNativeAvailability(Format3D format, bool multiLayer, bool native, Scene3DEditMode expected)
    {
        Assert.Equal(expected, Scene3DEditPolicy.Decide(format, multiLayer, native));
    }

    [Fact]
    public void Decide_RejectsUndefinedFormats()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Scene3DEditPolicy.Decide((Format3D)99, false, true));
    }

    [Fact]
    public void ForkedDocuments_GetTheForkedModeSubtitleAndSaveAs()
    {
        Assert.Equal(PersistenceMode.CopyOnEditForked, Scene3DEditPolicy.GetPersistenceMode(Scene3DEditMode.ForkOnFirstEdit, isForked: true));
        Assert.Equal(PersistenceMode.ExplicitSave, Scene3DEditPolicy.GetPersistenceMode(Scene3DEditMode.ForkOnFirstEdit, isForked: false, PersistenceMode.AutoSaveWithLocalSnapshots));
        Assert.Equal(PersistenceMode.AutoSaveWithLocalSnapshots, Scene3DEditPolicy.GetPersistenceMode(Scene3DEditMode.EditInPlace, false, PersistenceMode.AutoSaveWithLocalSnapshots));
        Assert.Equal(PersistenceMode.ReadOnly, Scene3DEditPolicy.GetPersistenceMode(Scene3DEditMode.ViewOnly, false));

        Assert.True(Scene3DEditPolicy.SaveRequiresSaveAs(Scene3DEditMode.ForkOnFirstEdit, isForked: true));
        Assert.False(Scene3DEditPolicy.SaveRequiresSaveAs(Scene3DEditMode.EditInPlace, isForked: false));
        Assert.Equal("Edited copy", Scene3DEditPolicy.GetSubtitle(Scene3DEditMode.ForkOnFirstEdit, isForked: true));
        Assert.Null(Scene3DEditPolicy.GetSubtitle(Scene3DEditMode.ForkOnFirstEdit, isForked: false));
        Assert.Equal(Scene3DEditPolicy.ViewOnlySubtitle, Scene3DEditPolicy.GetSubtitle(Scene3DEditMode.ViewOnly, isForked: false));
    }

    [Fact]
    public void SaveAsExtensionsFormatsAndTheSplatWarning()
    {
        Assert.Equal(".usdz", Scene3DEditPolicy.DefaultSaveAsExtension(Format3D.Ply));
        Assert.Equal(".usdz", Scene3DEditPolicy.DefaultSaveAsExtension(Format3D.Gltf));
        Assert.Equal(".usda", Scene3DEditPolicy.DefaultSaveAsExtension(Format3D.Usda));
        Assert.Equal(".usdc", Scene3DEditPolicy.DefaultSaveAsExtension(Format3D.Usdc));

        Assert.Equal(Format3D.Gltf, Scene3DEditPolicy.FormatFromExtension(".GLB"));
        Assert.Equal(Format3D.Usdz, Scene3DEditPolicy.FormatFromExtension("usdz"));
        Assert.Null(Scene3DEditPolicy.FormatFromExtension(".obj"));
        Assert.Null(Scene3DEditPolicy.FormatFromExtension(" "));

        Assert.True(Scene3DEditPolicy.RequiresNonStandardConversionWarning(Format3D.Ply, hasGaussianSplats: true));
        Assert.False(Scene3DEditPolicy.RequiresNonStandardConversionWarning(Format3D.Ply, hasGaussianSplats: false));
        Assert.False(Scene3DEditPolicy.RequiresNonStandardConversionWarning(Format3D.Usda, hasGaussianSplats: true));
    }

    [Fact]
    public void AutoSave_AllowsOnlySingleFileUsdEditedInPlace()
    {
        static PreviewDocument Doc(Format3D format, string path, bool multiLayer = false)
            => new(new Scene3DState { SourceFormat = format, IsMultiLayerUsd = multiLayer }, path);

        Assert.Equal(AutoSaveBlockReason.None, AutoSaveEligibility.Evaluate(Doc(Format3D.Usda, @"C:\scenes\a.usda")));
        Assert.Equal(AutoSaveBlockReason.None, AutoSaveEligibility.Evaluate(Doc(Format3D.Usdz, @"C:\scenes\a.usdz")));
        Assert.True(AutoSaveEligibility.IsSingleFileUsd(Doc(Format3D.Usdc, @"C:\scenes\a.usdc")));

        Assert.Equal(AutoSaveBlockReason.UnsupportedKind, AutoSaveEligibility.Evaluate(Doc(Format3D.Usda, @"C:\scenes\shot.usda", multiLayer: true)));
        Assert.Equal(AutoSaveBlockReason.UnsupportedKind, AutoSaveEligibility.Evaluate(Doc(Format3D.Gltf, @"C:\scenes\a.glb")));

        var forked = Doc(Format3D.Usda, @"C:\scenes\a.usda");
        forked.PersistenceMode = PersistenceMode.CopyOnEditForked;
        Assert.Equal(AutoSaveBlockReason.ForkedCopy, AutoSaveEligibility.Evaluate(forked));

        var viewOnly = Doc(Format3D.Usda, @"C:\scenes\a.usda");
        viewOnly.PersistenceMode = PersistenceMode.ReadOnly;
        Assert.Equal(AutoSaveBlockReason.ReadOnly, AutoSaveEligibility.Evaluate(viewOnly));
    }
}

public sealed class Scene3DPreferencesTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "PreviewClone.Core.Tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of the per-test temp folder.
        }
    }

    [Fact]
    public void Defaults_AreStudioWithTheGridAndUndefinedEnvironmentsSanitize()
    {
        Assert.Equal(EnvironmentPreset.Studio, PreviewPreferences.Default.Default3DEnvironment);
        Assert.True(PreviewPreferences.Default.Scene3DShowGrid);

        var hacked = PreviewPreferences.Default with { Default3DEnvironment = (EnvironmentPreset)42, Default3DRenderer = (RendererBackend3D)42 };
        var sanitized = hacked.Sanitize();

        Assert.Equal(EnvironmentPreset.Studio, sanitized.Default3DEnvironment);
        Assert.Equal(RendererBackend3D.Direct3D12Pbr, sanitized.Default3DRenderer);
    }

    [Fact]
    public async Task Scene3DFields_RoundTripThroughTheJsonStore()
    {
        var path = Path.Combine(_directory, "preferences.json");
        var expected = PreviewPreferences.Default with
        {
            Default3DRenderer = RendererBackend3D.OpenUsdStorm,
            Default3DEnvironment = EnvironmentPreset.Outdoor,
            Scene3DShowGrid = false,
        };
        await new JsonPreferencesStore(path).SaveAsync(expected, Ct);

        var store = new JsonPreferencesStore(path);
        await store.LoadAsync(Ct);

        Assert.Equal(expected, store.Current);
        using var json = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(path, Ct));
        Assert.Equal("Outdoor", json.RootElement.GetProperty("default3DEnvironment").GetString());
        Assert.False(json.RootElement.GetProperty("scene3DShowGrid").GetBoolean());
    }
}

public sealed class Scene3DCommandTests
{
    private static readonly TransformTrs Moved = TransformTrs.Identity with { Translate = new Vector3(1, 0, 0) };

    [Fact]
    public async Task Execute_AppliesInOrder_UndoRevertsInReverse()
    {
        var session = new RecordingSession();
        var first = new SetVisibilityEdit("/World/Box", PrimVisibility.Inherited, PrimVisibility.Invisible);
        var second = new SetTransformEdit("/World/Box", TransformTrs.Identity, Moved);
        var command = new Scene3DCommand(session, [first, second]);

        await command.ExecuteAsync(Ct);
        await command.UndoAsync(Ct);

        Assert.Equal(CommandCategory.Scene3D, command.Category);
        Assert.Equal("Hide", command.Description);
        Assert.Equal(["apply Hide", "apply Transform", "revert Transform", "revert Hide"], session.Log);
        Assert.Equal(2, command.AppliedEdits!.Count);
    }

    [Fact]
    public async Task Execute_RollsBackAppliedEditsWhenALaterEditFails()
    {
        var session = new RecordingSession { FailOn = "Transform" };
        var command = new Scene3DCommand(session, [new SetVisibilityEdit("/World/Box", PrimVisibility.Inherited, PrimVisibility.Invisible), new SetTransformEdit("/World/Box", TransformTrs.Identity, Moved)]);

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await command.ExecuteAsync(Ct));

        Assert.Equal(["apply Hide", "revert Hide"], session.Log);
        Assert.Null(command.AppliedEdits);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await command.UndoAsync(Ct));
    }

    [Fact]
    public async Task ConsecutiveDrags_MergeIntoOneStepWithinTheWindowOnly()
    {
        var clock = new ManualTimeProvider();
        var session = new RecordingSession();
        var key = new object();
        var step2 = Moved with { Translate = new Vector3(2, 0, 0) };
        var a = new Scene3DCommand(session, new SetTransformEdit("/World/Box", TransformTrs.Identity, Moved), key, clock);
        await a.ExecuteAsync(Ct);
        clock.Advance(TimeSpan.FromMilliseconds(100));
        var b = new Scene3DCommand(session, new SetTransformEdit("/World/Box", Moved, step2), key, clock);
        await b.ExecuteAsync(Ct);
        var otherKey = new Scene3DCommand(session, new SetTransformEdit("/World/Box", step2, Moved), new object(), clock);
        await otherKey.ExecuteAsync(Ct);

        Assert.True(a.TryMergeWith(b));
        var merged = Assert.IsType<SetTransformEdit>(a.Edits[0]);
        Assert.Equal(TransformTrs.Identity, merged.Before);
        Assert.Equal(step2, merged.After);
        Assert.False(a.TryMergeWith(otherKey));

        clock.Advance(Scene3DCommand.MergeWindow + TimeSpan.FromSeconds(1));
        var late = new Scene3DCommand(session, new SetTransformEdit("/World/Box", step2, Moved), key, clock);
        await late.ExecuteAsync(Ct);
        Assert.False(a.TryMergeWith(late));
    }

    [Fact]
    public async Task EditsOfOneGesture_AreOneStepHoweverLongItPauses_AndTwoGesturesAreTwo()
    {
        var clock = new ManualTimeProvider();
        var session = new RecordingSession();
        var stack = new UnifiedCommandStack();
        var previous = TransformTrs.Identity;
        async Task Scrub(long gesture, float x)
        {
            var next = Moved with { Translate = new Vector3(x, 0, 0) };
            await stack.ExecuteAsync(new Scene3DCommand(session, new SetTransformEdit("/World/Box", previous, next), new EditGestureKey(("trs", "/World/Box", 0), gesture), clock), Ct);
            previous = next;
        }

        await Scrub(1, 1);
        clock.Advance(Scene3DCommand.MergeWindow * 4);
        await Scrub(1, 2);
        await Scrub(2, 3); // the next drag follows at once and is still its own step

        Assert.Equal(2, stack.UndoCount);
    }

    [Fact]
    public void Edits_ValidatePathsAndDescribeThemselves()
    {
        Assert.ThrowsAny<ArgumentException>(() => new SetTransformEdit("World/Box", TransformTrs.Identity, Moved));
        Assert.ThrowsAny<ArgumentException>(() => new SetVisibilityEdit("", PrimVisibility.Inherited, PrimVisibility.Invisible));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ReorientStageEdit(UpAxis.Y, (UpAxis)7));
        Assert.ThrowsAny<ArgumentException>(() => new Scene3DCommand(new RecordingSession(), Array.Empty<Scene3DEdit>()));

        var reset = new SetMaterialInputEdit("/World/Looks/Red", MaterialChannel.Diffuse, new MaterialTextureConnection("/World/Looks/Red/Tex", "red.png"), MaterialDetachTexture.Instance);
        Assert.True(reset.IsResetValue);
        Assert.Equal("Reset Value", reset.Description);
        Assert.Equal(SceneChangeKind.Material, reset.ChangeKind);
        Assert.Equal("Show", new SetVisibilityEdit("/World/Box", PrimVisibility.Invisible, PrimVisibility.Inherited).Description);
        Assert.Equal(["/World/Box", "/World/Box_1"], new DuplicatePrimEdit("/World/Box", "/World/Box_1").AffectedPaths);

        var pivot = new ResetPivotEdit("/World/Box", TransformTrs.Identity with { Pivot = new Vector3(1, 2, 3) });
        Assert.Equal(Vector3.Zero, pivot.After.Pivot);
    }

    private sealed class RecordingSession : IScene3DSession
    {
        public event EventHandler<SceneChange>? Changed
        {
            add { }
            remove { }
        }

        public List<string> Log { get; } = [];

        public string? FailOn { get; init; }

        public SceneSnapshot Snapshot => throw new NotSupportedException();

        public double TimeCode => 0;

        public Scene3DEditMode EditPolicy => Scene3DEditMode.EditInPlace;

        public bool IsForked => false;

        public IReadOnlyList<string> Warnings => [];

        public Task<Scene3DEdit> ApplyAsync(Scene3DEdit edit, CancellationToken ct = default)
        {
            if (edit.Description == FailOn)
            {
                throw new InvalidOperationException("Simulated engine failure.");
            }

            Log.Add($"apply {edit.Description}");
            return Task.FromResult(edit);
        }

        public Task RevertAsync(Scene3DEdit appliedEdit, CancellationToken ct = default)
        {
            Log.Add($"revert {appliedEdit.Description}");
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ScenePrimInfo>> GetPrimChildrenAsync(string primPath, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<ScenePrimProperty>> GetPrimPropertiesAsync(string primPath, CancellationToken ct = default) => throw new NotSupportedException();

        public Task SetTimeAsync(double timeCode, CancellationToken ct = default) => Task.CompletedTask;

        public Task SaveAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task SaveAsAsync(string path, UsdSaveOptions options, CancellationToken ct = default) => Task.CompletedTask;

        public Task ExportUsdAsync(string path, UsdExportOptions options, CancellationToken ct = default) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
