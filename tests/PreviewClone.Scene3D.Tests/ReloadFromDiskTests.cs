using System.Numerics;
using System.Text;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Scene3D;

namespace PreviewClone.Scene3D.Tests;

/// <summary>
/// <see cref="Scene3DSession.ReloadFromDiskAsync"/>: an open in-place scene is replaced by its file (a restored version), edits
/// and undo keep working afterwards, the file-changed check starts again, and a file that cannot be opened changes nothing.
/// </summary>
[Collection(NativeCollection.Name)]
public sealed class ReloadFromDiskTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Reload_ReplacesTheSceneWithTheFile_AndEditsUndoAndSaveKeepWorking()
    {
        using var temp = new TempDirectory();
        using var engine = NativeTestEnvironment.CreateEngine();
        NativeTestEnvironment.RequireNative(engine);
        var path = UsdFixtures.WriteScene(temp);
        var (document, session) = await NativeTestEnvironment.OpenAsync(engine, path);
        await using var _ = document;
        Assert.True(session.CanReloadFromDisk);
        await session.SetTimeAsync(5, Ct);
        var before = await session.GetTransformAsync("/World/Box", Ct);
        var stale = await session.ApplyAsync(new SetTransformEdit("/World/Box", before, before with { Translate = new Vector3(7, 0, 0) }), Ct);

        // A restore replaces the file atomically with another version.
        ReplaceAtomically(path, UsdFixtures.SceneUsda.Replace("double3 xformOp:translate = (5, 0, 0)", "double3 xformOp:translate = (1, 2, 3)", StringComparison.Ordinal));
        Assert.True(await session.HasFileChangedAsync(Ct));
        var changes = new List<SceneChange>();
        session.Changed += (_, c) => changes.Add(c);

        await session.ReloadFromDiskAsync(Ct);

        Assert.Equal(new Vector3(1, 2, 3), session.Snapshot.Transforms.GetWorld("/World/Box", session.TimeCode).Translation);
        var change = Assert.Single(changes);
        Assert.True(change.Has(SceneChangeKind.Topology) && change.Has(SceneChangeKind.Stage) && change.Has(SceneChangeKind.Cameras) && change.Has(SceneChangeKind.Material));
        Assert.Equal(5, session.TimeCode); // still inside the file's time range
        Assert.False(await session.HasFileChangedAsync(Ct)); // the conflict check starts from the file as it is now
        Assert.True(session.CanReloadFromDisk);
        Assert.False(session.IsForked);
        Assert.Equal(PersistenceMode.ExplicitSave, document.PersistenceMode);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.RevertAsync(stale, Ct)); // undo records went with the old stage

        // New edits, their undo and an in-place save work on the reloaded stage.
        var restored = await session.GetTransformAsync("/World/Box", Ct);
        var moved = await session.ApplyAsync(new SetTransformEdit("/World/Box", restored, restored with { Translate = new Vector3(4, 4, 4) }), Ct);
        Assert.Equal(new Vector3(4, 4, 4), session.Snapshot.Transforms.GetWorld("/World/Box", session.TimeCode).Translation);
        await session.RevertAsync(moved, Ct);
        Assert.Equal(new Vector3(1, 2, 3), session.Snapshot.Transforms.GetWorld("/World/Box", session.TimeCode).Translation);
        await session.ApplyAsync(new SetTransformEdit("/World/Box", restored, restored with { Translate = new Vector3(4, 4, 4) }), Ct);
        await session.SaveAsync(Ct); // no conflict: the reload took the new file as the one the session knows

        var (copy, copySession) = await NativeTestEnvironment.OpenAsync(engine, path);
        await using (copy)
        {
            Assert.Equal(new Vector3(4, 4, 4), (await copySession.GetTransformAsync("/World/Box", Ct)).Translate);
        }
    }

    [Fact]
    public async Task Reload_OfAFileThatCannotBeOpened_LeavesTheSessionAndItsUndoAsTheyWere()
    {
        using var temp = new TempDirectory();
        using var engine = NativeTestEnvironment.CreateEngine();
        NativeTestEnvironment.RequireNative(engine);
        var path = UsdFixtures.WriteScene(temp);
        var (document, session) = await NativeTestEnvironment.OpenAsync(engine, path);
        await using var _ = document;
        var before = await session.GetTransformAsync("/World/Box", Ct);
        var applied = await session.ApplyAsync(new SetTransformEdit("/World/Box", before, before with { Translate = new Vector3(7, 0, 0) }), Ct);
        var snapshot = session.Snapshot;
        var changes = 0;
        session.Changed += (_, _) => changes++;

        ReplaceAtomically(path, "#usda 1.0\ndef Xform \"World\" {\n    def Cube \"Box\" {{{ this is not USD\n");

        await Assert.ThrowsAsync<InvalidDataException>(() => session.ReloadFromDiskAsync(Ct));

        Assert.Same(snapshot, session.Snapshot);
        Assert.Equal(0, changes);
        Assert.True(session.IsNative);
        await session.RevertAsync(applied, Ct); // the undo record still belongs to the open stage
        Assert.Equal(before.Translate, (await session.GetTransformAsync("/World/Box", Ct)).Translate);
        Assert.True(await session.HasFileChangedAsync(Ct)); // the other content is still reported as a change
    }

    [Fact]
    public async Task Reload_OfAUsdzPackage_ReadsTheNewPackage()
    {
        using var temp = new TempDirectory();
        using var engine = NativeTestEnvironment.CreateEngine();
        NativeTestEnvironment.RequireNative(engine);
        var source = UsdFixtures.WriteScene(temp);
        var package = temp.File("scene.usdz");
        var moved = temp.Write("moved.usda", UsdFixtures.SceneUsda.Replace("double3 xformOp:translate = (5, 0, 0)", "double3 xformOp:translate = (0, 9, 0)", StringComparison.Ordinal));
        var movedPackage = temp.File("moved.usdz");
        foreach (var (from, to) in new[] { (source, package), (moved, movedPackage) })
        {
            var (doc, s) = await NativeTestEnvironment.OpenAsync(engine, from);
            await using (doc)
            {
                await s.ExportUsdAsync(to, new UsdExportOptions(UsdFileFormat.Usdz), Ct);
            }
        }

        var (document, session) = await NativeTestEnvironment.OpenAsync(engine, package);
        await using var _ = document;
        Assert.True(session.CanReloadFromDisk);
        File.Replace(movedPackage, package, null);

        await session.ReloadFromDiskAsync(Ct);

        Assert.Equal(new Vector3(0, 9, 0), session.Snapshot.Transforms.GetWorld("/World/Box", session.TimeCode).Translation);
        Assert.NotNull(session.Snapshot.FindMaterial("/World/Looks/Textured")!.BaseColorTexture);
        Assert.False(await session.HasFileChangedAsync(Ct));
    }

    [Fact]
    public async Task Reload_IsNotOffered_ForImportsAndForkedDocuments()
    {
        using var temp = new TempDirectory();
        using var engine = NativeTestEnvironment.CreateEngine();
        var stl = temp.Write("part.stl", Encoding.ASCII.GetBytes("solid t\nfacet normal 0 0 1\nouter loop\nvertex 0 0 0\nvertex 1 0 0\nvertex 0 1 0\nendloop\nendfacet\nendsolid t\n"));
        var import = await engine.OpenAsync(new FileDocumentSource(stl), DocumentOpenOptions.Default, Ct);
        await using (import)
        {
            var session = engine.GetSession(import);
            Assert.False(session.CanReloadFromDisk);
            await Assert.ThrowsAsync<NotSupportedException>(() => session.ReloadFromDiskAsync(Ct));
        }

        NativeTestEnvironment.RequireNative(engine);
        var root = UsdFixtures.WriteComposed(temp);
        var (composed, composedSession) = await NativeTestEnvironment.OpenAsync(engine, root);
        await using (composed)
        {
            Assert.Equal(Scene3DEditMode.ForkOnFirstEdit, composedSession.EditPolicy);
            Assert.False(composedSession.CanReloadFromDisk); // multi-layer stages keep their fork rules
        }
    }

    private static void ReplaceAtomically(string path, string text)
    {
        var sibling = path + ".new";
        File.WriteAllText(sibling, text, new UTF8Encoding(false));
        File.Replace(sibling, path, null);
    }
}
