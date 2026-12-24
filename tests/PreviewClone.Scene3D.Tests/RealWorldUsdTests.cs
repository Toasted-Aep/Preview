using PreviewClone.Core.Abstractions.Scene3D;

namespace PreviewClone.Scene3D.Tests;

/// <summary>
/// Real-world files from the OpenUSD v26.11.1 source tree (read-only, M4-DESIGN §0 "Testing"). Paths are relative to
/// <c>native/thirdparty/src/OpenUSD-26.11.1/source/pxr</c>; the list is recorded in docs/progress/m4-scene3d.md.
/// </summary>
[Collection(NativeCollection.Name)]
public sealed class RealWorldUsdTests
{
    public static TheoryData<string, int> Files => new()
    {
        { "usdImaging/usdImagingGL/testenv/testUsdImagingGLSubdivisionOsd3/subdivMesh.usda", 1 },
        { "usdImaging/usdImagingGL/testenv/testUsdImagingGLDoubleSided/Ring.usda", 1 },
        { "usdImaging/usdImagingGL/testenv/testUsdImagingGLPointInstancer/pi_basic.usda", 1 },
        { "usdImaging/usdImagingGL/testenv/testUsdImagingGLUsdSkel/arm.usda", 1 },
        { "usdImaging/usdImagingGL/testenv/testUsdImagingGLAnimatedCamera/cameraMoving.usda", 1 },
        { "usdImaging/usdImagingGL/testenv/testUsdImagingGLInstancingWithMaterials/cubeShaded.usda", 1 },
        { "usd/bin/usddiff/testenv/testDiffToolIterateUsdz/a.usdz", 0 },
        { "usd/usd/testenv/testUsdUsdzFileFormat/single_usda.usdz", 0 },
    };

    [Theory]
    [MemberData(nameof(Files))]
    public async Task OpenSourceTreeFile_OpensWithoutErrors(string relativePath, int minimumMeshes)
    {
        var root = NativeTestEnvironment.RepoRoot is { } repo
            ? Directory.EnumerateDirectories(Path.Combine(repo, "native", "thirdparty", "src"), "OpenUSD-*").FirstOrDefault()
            : null;
        var path = root is null ? null : Path.Combine(root, "source", "pxr", relativePath.Replace('/', Path.DirectorySeparatorChar));
        if (path is null || !File.Exists(path))
        {
            Assert.Skip($"The OpenUSD source tree is not unpacked here ({relativePath}).");
        }

        using var engine = NativeTestEnvironment.CreateEngine();
        NativeTestEnvironment.RequireNative(engine);
        var (document, session) = await NativeTestEnvironment.OpenAsync(engine, path);
        await using var _ = document;
        var snapshot = session.Snapshot;

        Assert.NotEmpty(snapshot.Prims);
        Assert.True(snapshot.Meshes.Count >= minimumMeshes, $"{snapshot.Meshes.Count} meshes");
        Assert.True(session.Warnings.Count == 0, string.Join(Environment.NewLine, session.Warnings));
        Assert.All(snapshot.Meshes, m => Assert.True(m.Bounds.IsFinite));
        Assert.Equal(Scene3DEditPolicy.FormatFromExtension(Path.GetExtension(path)), session.SourceFormat);
        if (snapshot.StageInfo.HasTimeRange)
        {
            await session.SetTimeAsync(snapshot.StageInfo.EndTimeCode, TestContext.Current.CancellationToken);
            Assert.Equal(snapshot.StageInfo.EndTimeCode, session.TimeCode);
        }
    }
}
