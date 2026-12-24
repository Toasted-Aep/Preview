using System.Numerics;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Scene3D;
using PreviewClone.Core.Versioning;

namespace PreviewClone.Scene3D.Tests;

[Collection(NativeCollection.Name)]
public sealed class NativeEditTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Transform_DoUndo_MovesThePrimAndRaisesTransformChanges()
    {
        await using var scene = await SceneFixture.OpenAsync();
        var session = scene.Session;
        var before = await session.GetTransformAsync("/World/Box", Ct);
        var changes = new List<SceneChange>();
        session.Changed += (_, c) => changes.Add(c);

        var applied = await session.ApplyAsync(new SetTransformEdit("/World/Box", before, before with { Translate = new Vector3(5, 2, 0), RotateXyzDegrees = new Vector3(0, 90, 0) }, "Move"), Ct);

        Assert.Equal(new Vector3(5, 2, 0), session.Snapshot.Transforms.GetWorld("/World/Box", 0).Translation);
        Assert.Equal(90f, (await session.GetTransformAsync("/World/Box", Ct)).RotateXyzDegrees.Y, 3);
        Assert.Equal(new[] { "/World/Box" }, changes[^1].ChangedPrims);
        Assert.Equal(SceneChangeKind.Transform, changes[^1].Kind);
        Assert.False(session.IsForked);

        await session.RevertAsync(applied, Ct);
        Assert.Equal(new Vector3(5, 0, 0), session.Snapshot.Transforms.GetWorld("/World/Box", 0).Translation);
        Assert.Equal(before, await session.GetTransformAsync("/World/Box", Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.RevertAsync(applied, Ct));
    }

    [Fact]
    public async Task Visibility_DoUndo()
    {
        await using var scene = await SceneFixture.OpenAsync();
        var session = scene.Session;

        var applied = await session.ApplyAsync(new SetVisibilityEdit("/World/Box", PrimVisibility.Inherited, PrimVisibility.Invisible), Ct);
        Assert.Equal(PrimVisibility.Invisible, session.Snapshot.FindPrim("/World/Box")!.Visibility);
        Assert.False(session.Snapshot.IsEffectivelyVisible("/World/Box"));

        await session.RevertAsync(applied, Ct);
        Assert.Equal(PrimVisibility.Inherited, session.Snapshot.FindPrim("/World/Box")!.Visibility);
    }

    [Fact]
    public async Task MaterialColor_AndTextureDetach_DoUndo()
    {
        await using var scene = await SceneFixture.OpenAsync();
        var session = scene.Session;
        var red = await session.GetMaterialChannelAsync("/World/Looks/Red", MaterialChannel.Diffuse, Ct);
        var connection = await session.GetMaterialChannelAsync("/World/Looks/Textured", MaterialChannel.Diffuse, Ct);
        Assert.Equal(new MaterialColorValue(new Vector3(1, 0, 0)), red);
        Assert.IsType<MaterialTextureConnection>(connection);

        var recolor = await session.ApplyAsync(new SetMaterialInputEdit("/World/Looks/Red", MaterialChannel.Diffuse, red, new MaterialColorValue(new Vector3(0, 1, 0))), Ct);
        var detach = await session.ApplyAsync(new SetMaterialInputEdit("/World/Looks/Textured", MaterialChannel.Diffuse, connection, MaterialDetachTexture.Instance), Ct);

        Assert.Equal(new Vector3(0, 1, 0), session.Snapshot.FindMaterial("/World/Looks/Red")!.BaseColor);
        Assert.Null(session.Snapshot.FindMaterial("/World/Looks/Textured")!.BaseColorTexture);
        Assert.IsType<MaterialColorValue>(await session.GetMaterialChannelAsync("/World/Looks/Textured", MaterialChannel.Diffuse, Ct));

        await session.RevertAsync(detach, Ct);
        await session.RevertAsync(recolor, Ct);
        Assert.Equal(new Vector3(1, 0, 0), session.Snapshot.FindMaterial("/World/Looks/Red")!.BaseColor);
        Assert.NotNull(session.Snapshot.FindMaterial("/World/Looks/Textured")!.BaseColorTexture);
    }

    [Fact]
    public async Task Duplicate_CreatesAUniqueSibling_UndoRemovesIt()
    {
        await using var scene = await SceneFixture.OpenAsync();
        var session = scene.Session;
        var triangles = session.Snapshot.TriangleCount;

        var first = (DuplicatePrimEdit)await session.ApplyAsync(new DuplicatePrimEdit("/World/Box"), Ct);
        var second = (DuplicatePrimEdit)await session.ApplyAsync(new DuplicatePrimEdit("/World/Box"), Ct);

        Assert.Equal("/World/Box" + ScenePath.CopySuffix, first.NewPath);
        Assert.Equal("/World/Box" + ScenePath.CopySuffix + "2", second.NewPath);
        Assert.Equal(triangles + 24, session.Snapshot.TriangleCount);
        Assert.Equal(new Vector3(5, 0, 0), session.Snapshot.Transforms.GetWorld(first.NewPath!, 0).Translation);

        await session.RevertAsync(second, Ct);
        await session.RevertAsync(first, Ct);
        Assert.Null(session.Snapshot.FindPrim(first.NewPath!));
        Assert.Equal(triangles, session.Snapshot.TriangleCount);
    }

    [Fact]
    public async Task Cameras_AddChangeLockRemove_DoUndo()
    {
        await using var scene = await SceneFixture.OpenAsync();
        var session = scene.Session;
        var added = new SceneCamera("/World/Shot") { FocalLengthMm = 50, ClippingNear = 0.5, ClippingFar = 500 };

        var add = await session.ApplyAsync(new AddCameraEdit(added, Matrix4x4.CreateTranslation(1, 2, 3)), Ct);
        var shot = session.Snapshot.Cameras.Single(c => c.Path == "/World/Shot");
        Assert.Equal(50, shot.FocalLengthMm, 3);
        Assert.Equal(new Vector3(1, 2, 3), session.Snapshot.Transforms.GetWorld("/World/Shot", 0).Translation);

        var cam = session.Snapshot.Cameras.Single(c => c.Path == "/World/Cam");
        var change = await session.ApplyAsync(new SetCameraEdit(cam, cam with { FocalLengthMm = 85, IsLocked = true }), Ct);
        var locked = session.Snapshot.Cameras.Single(c => c.Path == "/World/Cam");
        Assert.Equal((85.0, true), (locked.FocalLengthMm, locked.IsLocked));

        var remove = await session.ApplyAsync(new RemoveCameraEdit(locked, session.Snapshot.Transforms.GetWorld("/World/Cam", 0)), Ct);
        Assert.DoesNotContain(session.Snapshot.Cameras, c => c.Path == "/World/Cam");

        await session.RevertAsync(remove, Ct);
        await session.RevertAsync(change, Ct);
        await session.RevertAsync(add, Ct);
        var restored = Assert.Single(session.Snapshot.Cameras);
        Assert.Equal(("/World/Cam", 35.0, false), (restored.Path, restored.FocalLengthMm, restored.IsLocked));
    }

    [Fact]
    public async Task Pivot_SetAndReset_KeepThePlacement()
    {
        await using var scene = await SceneFixture.OpenAsync();
        var session = scene.Session;
        var before = await session.GetTransformAsync("/World/Box", Ct);
        var rotate = await session.ApplyAsync(new SetTransformEdit("/World/Box", before, before with { RotateXyzDegrees = new Vector3(0, 0, 45) }, "Rotate"), Ct);
        var rotated = await session.GetTransformAsync("/World/Box", Ct);
        var world = session.Snapshot.Transforms.GetWorld("/World/Box", 0);

        var pivot = await session.ApplyAsync(new SetPivotEdit("/World/Box", rotated, new Vector3(1, 1, 0)), Ct);
        AssertNear(world, session.Snapshot.Transforms.GetWorld("/World/Box", 0));
        Assert.Equal(new Vector3(1, 1, 0), (await session.GetTransformAsync("/World/Box", Ct)).Pivot);

        var reset = await session.ApplyAsync(new ResetPivotEdit("/World/Box", await session.GetTransformAsync("/World/Box", Ct)), Ct);
        AssertNear(world, session.Snapshot.Transforms.GetWorld("/World/Box", 0));
        Assert.Equal(Vector3.Zero, (await session.GetTransformAsync("/World/Box", Ct)).Pivot);

        await session.RevertAsync(reset, Ct);
        await session.RevertAsync(pivot, Ct);
        await session.RevertAsync(rotate, Ct);
        Assert.Equal(before, await session.GetTransformAsync("/World/Box", Ct));
    }

    [Fact]
    public async Task ReorientStage_DoUndo()
    {
        await using var scene = await SceneFixture.OpenAsync();
        var session = scene.Session;
        SceneChange? change = null;
        session.Changed += (_, c) => change = c;

        var applied = await session.ApplyAsync(new ReorientStageEdit(UpAxis.Y, UpAxis.Z), Ct);
        Assert.Equal(UpAxis.Z, session.Snapshot.StageInfo.UpAxis);
        Assert.True(change!.Has(SceneChangeKind.Stage));

        await session.RevertAsync(applied, Ct);
        Assert.Equal(UpAxis.Y, session.Snapshot.StageInfo.UpAxis);
    }

    [Fact]
    public async Task Commands_MergeADrag_AndUndoRedoThroughTheDocumentStack()
    {
        await using var scene = await SceneFixture.OpenAsync();
        var (document, session) = (scene.Document, scene.Session);
        var start = await session.GetTransformAsync("/World/Box", Ct);
        var key = new object();
        var previous = start;
        for (var step = 1; step <= 3; step++)
        {
            var next = previous with { Translate = start.Translate + new Vector3(step, 0, 0) };
            await document.UndoStack.ExecuteAsync(new Scene3DCommand(session, new SetTransformEdit("/World/Box", previous, next, "Move"), key), Ct);
            previous = next;
        }

        Assert.Equal(1, document.UndoStack.UndoCount);
        Assert.Equal(8f, session.Snapshot.Transforms.GetWorld("/World/Box", 0).Translation.X);

        Assert.True(await document.UndoStack.UndoAsync(Ct));
        Assert.Equal(start, await session.GetTransformAsync("/World/Box", Ct));
        Assert.Equal(5f, session.Snapshot.Transforms.GetWorld("/World/Box", 0).Translation.X);

        Assert.True(await document.UndoStack.RedoAsync(Ct));
        Assert.Equal(8f, session.Snapshot.Transforms.GetWorld("/World/Box", 0).Translation.X);
        Assert.True(await document.UndoStack.UndoAsync(Ct));
        Assert.Equal(5f, session.Snapshot.Transforms.GetWorld("/World/Box", 0).Translation.X);
    }

    [Fact]
    public async Task Command_RollsBackItsAppliedEdits_WhenALaterEditFails()
    {
        await using var scene = await SceneFixture.OpenAsync();
        var (document, session) = (scene.Document, scene.Session);
        var hide = new SetVisibilityEdit("/World/Box", PrimVisibility.Inherited, PrimVisibility.Invisible);
        var missing = new SetVisibilityEdit("/World/DoesNotExist", PrimVisibility.Inherited, PrimVisibility.Invisible);

        await Assert.ThrowsAnyAsync<Exception>(() => document.UndoStack.ExecuteAsync(new Scene3DCommand(session, [hide, missing]), Ct));

        Assert.Equal(PrimVisibility.Inherited, session.Snapshot.FindPrim("/World/Box")!.Visibility);
        Assert.Equal(0, document.UndoStack.UndoCount);
    }

    [Fact]
    public async Task SaveInPlace_RecordsAVersionFirst_AndReopensWithTheEdit()
    {
        var versions = new RecordingVersionStore();
        await using var scene = await SceneFixture.OpenAsync(versions);
        var session = scene.Session;
        var before = await session.GetTransformAsync("/World/Box", Ct);
        await session.ApplyAsync(new SetTransformEdit("/World/Box", before, before with { Translate = new Vector3(7, 0, 0) }), Ct);

        await session.SaveAsync(Ct);

        var request = Assert.Single(versions.Requests);
        Assert.Equal((scene.Path, VersionReasons.BeforeSave, true, DocumentKind.Scene3D), (request.Path, request.Reason, request.SkipIfUnchanged, request.Kind));
        Assert.True(AutoSaveEligibility.IsSingleFileUsd(scene.Document));
        await scene.Document.DisposeAsync();
        var (reopened, copy) = await NativeTestEnvironment.OpenAsync(scene.Engine, scene.Path);
        await using var _ = reopened;
        Assert.Equal(new Vector3(7, 0, 0), copy.Snapshot.Transforms.GetWorld("/World/Box", 0).Translation);
        Assert.NotNull(copy.Snapshot.FindMaterial("/World/Looks/Textured")!.BaseColorTexture);
    }

    [Fact]
    public async Task Save_RefusesAFileThatAnotherProgramChanged_UntilTheOverwriteIsAccepted()
    {
        var versions = new RecordingVersionStore();
        await using var scene = await SceneFixture.OpenAsync(versions);
        var session = scene.Session;
        var before = await session.GetTransformAsync("/World/Box", Ct);
        await session.ApplyAsync(new SetTransformEdit("/World/Box", before, before with { Translate = new Vector3(7, 0, 0) }), Ct);
        Assert.False(await session.HasFileChangedAsync(Ct));

        var foreign = UsdFixtures.SceneUsda + "\n# edited elsewhere\n";
        await File.WriteAllTextAsync(scene.Path, foreign, Ct);

        Assert.True(await session.HasFileChangedAsync(Ct));
        var ex = await Assert.ThrowsAsync<Scene3DSaveConflictException>(() => session.SaveAsync(Ct));
        Assert.Equal(scene.Path, ex.Path);
        Assert.Equal(foreign, await File.ReadAllTextAsync(scene.Path, Ct));
        Assert.Empty(versions.Requests);

        await session.SaveAsync(overwriteChangedFile: true, Ct);

        Assert.Single(versions.Requests); // the other program's version went to the history first
        Assert.DoesNotContain("edited elsewhere", await File.ReadAllTextAsync(scene.Path, Ct), StringComparison.Ordinal);
        Assert.False(await session.HasFileChangedAsync(Ct));
        await session.SaveAsync(Ct);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(scene.Path)!, "*.usd*"));
    }

    [Fact]
    public async Task UndoAfterASave_RestoresTheOldPlacement_AndCanBeSaved()
    {
        await using var scene = await SceneFixture.OpenAsync();
        var session = scene.Session;
        var before = await session.GetTransformAsync("/World/Box", Ct);
        var applied = await session.ApplyAsync(new SetTransformEdit("/World/Box", before, before with { Translate = new Vector3(7, 0, 0) }), Ct);
        await session.SaveAsync(Ct); // the root layer is reloaded from the new file

        await session.RevertAsync(applied, Ct);

        Assert.Equal(before.Translate, (await session.GetTransformAsync("/World/Box", Ct)).Translate);
        await session.SaveAsync(Ct);
        var (copy, copySession) = await NativeTestEnvironment.OpenAsync(scene.Engine, scene.Path);
        await using (copy)
        {
            Assert.Equal(before.Translate, (await copySession.GetTransformAsync("/World/Box", Ct)).Translate);
        }
    }

    [Fact]
    public async Task SaveAfterSaveAs_ChecksTheNewFileToo()
    {
        await using var scene = await SceneFixture.OpenAsync();
        var session = scene.Session;
        var copy = Path.Combine(Path.GetDirectoryName(scene.Path)!, "copy.usda");
        await session.SaveAsAsync(copy, new UsdSaveOptions(UsdFileFormat.Usda, Flatten: false), Ct);
        await session.SaveAsync(Ct);

        await File.AppendAllTextAsync(copy, "\n# edited elsewhere\n", Ct);
        await Assert.ThrowsAsync<Scene3DSaveConflictException>(() => session.SaveAsync(Ct));
        Assert.EndsWith("# edited elsewhere\n", await File.ReadAllTextAsync(copy, Ct), StringComparison.Ordinal);

        await session.SaveAsync(overwriteChangedFile: true, Ct);
        await session.SaveAsync(Ct);
    }

    [Fact]
    public async Task FailedFirstEdit_DoesNotTurnTheDocumentIntoAnEditedCopy()
    {
        using var temp = new TempDirectory();
        using var engine = NativeTestEnvironment.CreateEngine();
        NativeTestEnvironment.RequireNative(engine);
        var (document, session) = await NativeTestEnvironment.OpenAsync(engine, UsdFixtures.WriteComposed(temp));
        await using var _ = document;

        await Assert.ThrowsAnyAsync<Exception>(() => session.ApplyAsync(new SetVisibilityEdit("/Root/DoesNotExist", PrimVisibility.Inherited, PrimVisibility.Invisible), Ct));

        Assert.False(session.IsForked);
        Assert.Null(session.Subtitle);
        Assert.Equal(PersistenceMode.ExplicitSave, document.PersistenceMode);
    }

    [Fact]
    public async Task MultiLayerStage_AutoForksOnFirstEdit_AndSavesAsAFlattenedCopy()
    {
        using var temp = new TempDirectory();
        using var engine = NativeTestEnvironment.CreateEngine();
        NativeTestEnvironment.RequireNative(engine);
        var root = UsdFixtures.WriteComposed(temp);
        var originals = Directory.GetFiles(temp.Path).ToDictionary(f => f, File.ReadAllBytes);
        var (document, session) = await NativeTestEnvironment.OpenAsync(engine, root);
        await using var _ = document;
        Assert.Equal(PersistenceMode.ExplicitSave, document.PersistenceMode);
        Assert.Null(session.Subtitle);

        var before = await session.GetTransformAsync("/Root/FromSub", Ct);
        await session.ApplyAsync(new SetTransformEdit("/Root/FromSub", before, before with { Translate = new Vector3(3, 6, 0) }), Ct);

        Assert.True(session.IsForked);
        Assert.Equal(PersistenceMode.CopyOnEditForked, document.PersistenceMode);
        Assert.Equal("Edited copy", session.Subtitle);
        Assert.Equal(new Vector3(3, 6, 0), session.Snapshot.Transforms.GetWorld("/Root/FromSub", 0).Translation);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.SaveAsync(Ct));

        var copyPath = temp.File("copy.usda");
        await session.SaveAsAsync(copyPath, new UsdSaveOptions(UsdFileFormat.Usda, Flatten: true), Ct);

        Assert.All(originals, pair => Assert.Equal(pair.Value, File.ReadAllBytes(pair.Key)));
        Assert.False(session.IsForked);
        Assert.Equal(Scene3DEditMode.EditInPlace, session.EditPolicy);
        Assert.Equal(copyPath, document.FilePath);
        Assert.False(Assert.IsType<Scene3DState>(document.Payload).IsMultiLayerUsd);
        await document.DisposeAsync();

        var (reopened, copy) = await NativeTestEnvironment.OpenAsync(engine, copyPath);
        await using var __ = reopened;
        Assert.False(copy.Snapshot.StageInfo.IsMultiLayer);
        Assert.Equal(new Vector3(3, 6, 0), copy.Snapshot.Transforms.GetWorld("/Root/FromSub", 0).Translation);
        Assert.Equal("Cone", copy.Snapshot.FindPrim("/Root/Payloaded/Geo")!.TypeName);
    }

    [Fact]
    public async Task GltfImport_ForksIntoANativeStage_AndSavesAsUsdzWithItsTexture()
    {
        using var temp = new TempDirectory();
        using var engine = NativeTestEnvironment.CreateEngine();
        NativeTestEnvironment.RequireNative(engine);
        var path = temp.Write("quad.gltf", GltfBuilder.TexturedScene(embedImageInBuffer: false).ToGltf());
        var (document, session) = await NativeTestEnvironment.OpenAsync(engine, path);
        await using var _ = document;
        Assert.False(session.IsNative);
        Assert.Equal(Scene3DEditMode.ForkOnFirstEdit, session.EditPolicy);
        var meshPath = session.Snapshot.Meshes.Single().PrimPath;
        var material = session.Snapshot.Meshes.Single().Parts[0].MaterialPath!;

        var changes = new List<SceneChange>();
        session.Changed += (_, c) => changes.Add(c);
        await session.ApplyAsync(new SetVisibilityEdit("/quad/Parent/Eye", PrimVisibility.Inherited, PrimVisibility.Invisible), Ct);

        Assert.True(session.IsNative);
        Assert.True(session.IsForked);
        Assert.True(changes[^1].Has(SceneChangeKind.Stage));
        Assert.Equal(PersistenceMode.CopyOnEditForked, document.PersistenceMode);
        Assert.Equal(meshPath, session.Snapshot.Meshes.Single().PrimPath);
        Assert.NotNull(session.Snapshot.FindMaterial(material)!.BaseColorTexture);
        Assert.Equal(".usdz", Scene3DEditPolicy.DefaultSaveAsExtension(session.SourceFormat));

        var target = temp.File("quad.usdz");
        await session.SaveAsAsync(target, new UsdSaveOptions(UsdFileFormat.Usdz, Flatten: false), Ct);
        Assert.Equal(Format3D.Usdz, session.SourceFormat);
        await document.DisposeAsync();

        var (reopened, copy) = await NativeTestEnvironment.OpenAsync(engine, target);
        await using var __ = reopened;
        Assert.Equal(meshPath, copy.Snapshot.Meshes.Single().PrimPath);
        Assert.True(copy.Snapshot.FindMaterial(material)!.BaseColorTexture!.LoadBytes().Span.StartsWith(new byte[] { 0x89, (byte)'P' }));
        Assert.Equal(PrimVisibility.Invisible, copy.Snapshot.FindPrim("/quad/Parent/Eye")!.Visibility);
        Assert.Equal(24, copy.Snapshot.StageInfo.EndTimeCode);
    }

    [Fact]
    public async Task SplatImport_ExportsUsdcWithoutForking_AndWarnsAboutTheNonStandardSchema()
    {
        using var temp = new TempDirectory();
        using var engine = NativeTestEnvironment.CreateEngine();
        NativeTestEnvironment.RequireNative(engine);
        var (document, session) = await NativeTestEnvironment.OpenAsync(engine, temp.Write("cloud.ply", Fixtures.PlySplats(16, 1)));
        await using var _ = document;
        Assert.True(Assert.IsType<Scene3DState>(document.Payload).HasGaussianSplats);

        await session.ExportUsdAsync(temp.File("cloud.usdc"), new UsdExportOptions(UsdFileFormat.Usdc), Ct);

        Assert.False(session.IsForked);
        Assert.False(session.IsNative);
        Assert.Contains(Scene3DEditPolicy.NonStandardSplatConversionWarning, session.Warnings);
        var (exported, copy) = await NativeTestEnvironment.OpenAsync(engine, temp.File("cloud.usdc"));
        await using var __ = exported;
        var cloud = Assert.Single(copy.Snapshot.SplatClouds);
        Assert.Equal((16, 1), (cloud.Count, cloud.ShDegree));
        Assert.True(copy.HasGaussianSplats);
        Assert.Equal(session.Snapshot.SplatClouds[0].Positions[5], cloud.Positions[5]);
    }

    [Theory]
    [InlineData("mesh.ply")]
    [InlineData("cube.stl")]
    [InlineData("quad.glb")]
    public async Task Imports_ConvertThroughTheAuthoringHelpers_AndReopenAsUsdaWithTheSameGeometry(string name)
    {
        using var temp = new TempDirectory();
        using var engine = NativeTestEnvironment.CreateEngine();
        NativeTestEnvironment.RequireNative(engine);
        var bytes = Path.GetExtension(name) switch
        {
            ".ply" => Fixtures.PlyAsciiMesh(),
            ".stl" => Fixtures.StlBinary(Fixtures.CubeTriangles()),
            _ => GltfBuilder.TexturedScene(embedImageInBuffer: true).ToGlb(),
        };
        var (document, session) = await NativeTestEnvironment.OpenAsync(engine, temp.Write(name, bytes));
        await using var _ = document;
        var expected = session.Snapshot;

        await session.ExportUsdAsync(temp.File("out.usda"), new UsdExportOptions(UsdFileFormat.Usda), Ct);

        var (reopened, copy) = await NativeTestEnvironment.OpenAsync(engine, temp.File("out.usda"));
        await using var __ = reopened;
        Assert.Equal(expected.TriangleCount, copy.Snapshot.TriangleCount);
        Assert.Equal(expected.Meshes.Select(m => m.PrimPath).Order(), copy.Snapshot.Meshes.Select(m => m.PrimPath).Order());
        Assert.Equal(expected.StageInfo.DefaultPrimPath, copy.Snapshot.StageInfo.DefaultPrimPath);
        Assert.Equal(expected.StageInfo.UpAxis, copy.Snapshot.StageInfo.UpAxis);
        var bounds = expected.ComputeWorldBounds(0);
        var copyBounds = copy.Snapshot.ComputeWorldBounds(0);
        Assert.Equal(bounds.Min.X, copyBounds.Min.X, 3);
        Assert.Equal(bounds.Max.Y, copyBounds.Max.Y, 3);
        Assert.Equal(expected.Materials.Count, copy.Snapshot.Materials.Count);
        if (name.EndsWith(".glb", StringComparison.Ordinal))
        {
            // Imported textures are copied next to the export and re-anchored relative to it.
            Assert.Single(Directory.GetFiles(temp.File("out_textures")));
            Assert.Equal(expected.Materials[0].BaseColorTexture!.LoadBytes().ToArray(), copy.Snapshot.Materials[0].BaseColorTexture!.LoadBytes().ToArray());
        }
    }

    [Fact]
    public async Task UsdzExport_CanBeUnpackedNextToTheFile()
    {
        await using var scene = await SceneFixture.OpenAsync();
        var target = Path.Combine(Path.GetDirectoryName(scene.Path)!, "pack.usdz");

        await scene.Session.ExportUsdAsync(target, new UsdExportOptions(UsdFileFormat.Usdz, UnpackToFolder: true), Ct);

        var folder = Path.Combine(Path.GetDirectoryName(scene.Path)!, "pack");
        Assert.True(File.Exists(target));
        Assert.Contains(Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories), f => f.EndsWith(".png", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(Directory.EnumerateFiles(folder), f => Path.GetExtension(f).StartsWith(".usd", StringComparison.OrdinalIgnoreCase));
    }

    private static void AssertNear(Matrix4x4 expected, Matrix4x4 actual)
    {
        for (var row = 0; row < 4; row++)
        {
            for (var column = 0; column < 4; column++)
            {
                Assert.Equal(expected[row, column], actual[row, column], 3);
            }
        }
    }

    /// <summary>A fresh copy of <see cref="UsdFixtures.SceneUsda"/> opened in place by its own engine.</summary>
    private sealed class SceneFixture : IAsyncDisposable
    {
        private readonly TempDirectory _temp;

        private SceneFixture(TempDirectory temp, Scene3DEngine engine, string path, PreviewDocument document, Scene3DSession session)
        {
            _temp = temp;
            Engine = engine;
            Path = path;
            Document = document;
            Session = session;
        }

        public Scene3DEngine Engine { get; }

        public string Path { get; }

        public PreviewDocument Document { get; }

        public Scene3DSession Session { get; }

        public static async Task<SceneFixture> OpenAsync(IVersionStore? versions = null)
        {
            var temp = new TempDirectory();
            var engine = new Scene3DEngine(new Scene3DEngineOptions { NativeDirectory = NativeTestEnvironment.NativeDirectory }, versions);
            try
            {
                NativeTestEnvironment.RequireNative(engine);
                var path = UsdFixtures.WriteScene(temp);
                var (document, session) = await NativeTestEnvironment.OpenAsync(engine, path);
                return new SceneFixture(temp, engine, path, document, session);
            }
            catch
            {
                engine.Dispose();
                temp.Dispose();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Document.DisposeAsync();
            Engine.Dispose();
            _temp.Dispose();
        }
    }

    /// <summary>Records version snapshot requests.</summary>
    private sealed class RecordingVersionStore : IVersionStore
    {
        public List<VersionSnapshotRequest> Requests { get; } = [];

        public Task<VersionId> SnapshotAsync(string path, string reason, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<VersionInfo>> ListAsync(string path, CancellationToken ct = default) => throw new NotSupportedException();

        public Task RestoreAsync(VersionId id, string targetPath, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<VersionInfo?> SnapshotAsync(VersionSnapshotRequest request, CancellationToken ct = default)
        {
            lock (Requests)
            {
                Requests.Add(request);
            }

            return Task.FromResult<VersionInfo?>(null);
        }

        public Task<VersionInfo?> GetAsync(VersionId id, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<Stream> OpenReadAsync(VersionId id, CancellationToken ct = default) => throw new NotSupportedException();

        public Task DeleteAsync(VersionId id, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<PruneReport> PruneAsync(RetentionPolicy policy, IReadOnlyCollection<VersionId> protectedVersions, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<int> DeleteAllAsync(CancellationToken ct = default) => throw new NotSupportedException();

        public Task<VersionStoreStats> StatsAsync(CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<VersionInfo>> ListByIdentityAsync(FileIdentity identity, CancellationToken ct = default) => throw new NotSupportedException();

        public Task MarkAsync(VersionId id, VersionMark mark, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
