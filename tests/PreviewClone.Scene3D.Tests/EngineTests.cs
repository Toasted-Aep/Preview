using System.IO.Compression;
using System.Numerics;
using System.Text;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Scene3D;
using PreviewClone.Scene3D.Native;

namespace PreviewClone.Scene3D.Tests;

public sealed class FormatSnifferTests
{
    public static TheoryData<string, Format3D> Headers => new()
    {
        { "PXR-USDC\0\0\0\0", Format3D.Usdc },
        { "#usda 1.0\n(\n)", Format3D.Usda },
        { "ply\nformat ascii 1.0\n", Format3D.Ply },
        { "glTF\x02\0\0\0", Format3D.Gltf },
        { "  {\"asset\": {\"version\": \"2.0\"}}", Format3D.Gltf },
        { "solid cube\n facet normal 0 0 1\n", Format3D.Stl },
    };

    [Theory]
    [MemberData(nameof(Headers))]
    public void Signatures_AreRecognised(string header, Format3D expected)
        => Assert.Equal(expected, Scene3DFormatSniffer.Sniff(Encoding.Latin1.GetBytes(header)));

    [Fact]
    public void ZipWithAUsdFirstMember_IsUsdz_ButOtherZipsAreNot()
    {
        Assert.Equal(Format3D.Usdz, Scene3DFormatSniffer.Sniff(Zip("scene.usdc", "a.png")));
        Assert.Null(Scene3DFormatSniffer.Sniff(Zip("readme.txt", "scene.usda")));
    }

    [Fact]
    public void VdbMagic_AndBinaryStlByExactLength_AreRecognised()
    {
        var vdb = new byte[16];
        BitConverter.TryWriteBytes(vdb, 0x56444220L);
        Assert.Equal(Format3D.Vdb, Scene3DFormatSniffer.Sniff(vdb));

        var stl = Fixtures.StlBinary(Fixtures.CubeTriangles());
        Assert.Null(Scene3DFormatSniffer.Sniff(stl));
        Assert.Equal(Format3D.Stl, Scene3DFormatSniffer.Sniff(stl.AsSpan(0, 512), stl.Length));
        Assert.Null(Scene3DFormatSniffer.Sniff(stl.AsSpan(0, 512), stl.Length + 1));
    }

    [Fact]
    public void CanOpen_ChecksTheHeaderAgainstTheExtension()
    {
        using var engine = new Scene3DEngine();
        var usda = "#usda 1.0\n"u8.ToArray();
        Assert.True(engine.CanOpen(".usda", usda));
        Assert.True(engine.CanOpen("usd", usda));
        Assert.False(engine.CanOpen(".usdc", usda));
        Assert.False(engine.CanOpen(".glb", "{\"asset\":{}}"u8));
        Assert.True(engine.CanOpen(".stl", new byte[100]));
        Assert.True(engine.CanOpen(string.Empty, "ply\n"u8));
        Assert.False(engine.CanOpen(".obj", usda));
        Assert.Equal(DocumentKind.Scene3D, engine.Kind);
        Assert.Equal(new[] { ".usd", ".usda", ".usdc", ".usdz", ".ply", ".stl", ".vdb", ".gltf", ".glb" }, engine.SupportedExtensions);
    }

    private static byte[] Zip(params string[] names)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var name in names)
            {
                using var entry = zip.CreateEntry(name, CompressionLevel.NoCompression).Open();
                entry.Write("x"u8);
            }
        }

        return buffer.ToArray();
    }
}

public sealed class UsdWorkerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Work_RunsInOrderOnOneDedicatedThread_AndFaultsPropagate()
    {
        using var worker = new UsdWorker();
        var threads = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => worker.InvokeAsync(_ => Environment.CurrentManagedThreadId, Ct)));

        Assert.Single(threads.Distinct());
        Assert.NotEqual(Environment.CurrentManagedThreadId, threads[0]);
        Assert.True(await worker.InvokeAsync(_ => worker.IsWorkerThread, Ct));
        await Assert.ThrowsAsync<InvalidDataException>(() => worker.InvokeAsync<int>(_ => throw new InvalidDataException("bad"), Ct));
    }

    [Fact]
    public async Task QueuedWork_IsCancelledWithoutWaiting_RunningWorkCompletes()
    {
        using var worker = new UsdWorker();
        using var gate = new ManualResetEventSlim();
        using var cts = new CancellationTokenSource();
        var blocker = worker.InvokeAsync(_ => gate.Wait(TimeSpan.FromSeconds(30)), Ct);
        var queuedRan = false;
        var queued = worker.InvokeAsync(_ => queuedRan = true, cts.Token);

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        gate.Set();
        Assert.True(await blocker);
        await worker.InvokeAsync(_ => { }, Ct);
        Assert.False(queuedRan);

        worker.Dispose();
        Assert.True(worker.IsDisposed);
        Assert.Throws<ObjectDisposedException>(() => { _ = worker.InvokeAsync(_ => 1, Ct); });
    }
}

public sealed class EngineCapabilityTests
{
    [Fact]
    public void Capabilities_ReportTheNativeEngine_WithStormUnprobed()
    {
        using var engine = NativeTestEnvironment.CreateEngine();
        NativeTestEnvironment.RequireNative(engine);

        var caps = engine.Capabilities;
        Assert.True(caps.NativeUsdAvailable);
        Assert.True(caps.VolumesAvailable);
        Assert.False(caps.StormAvailable);
        Assert.Equal(NativeTestEnvironment.NativeDirectory, Pv3dLibrary.LoadedDirectory, ignoreCase: true);
        Assert.False(string.IsNullOrWhiteSpace(Scene3DEngineCapabilities.Arm64Reason));
    }

    [Fact]
    public async Task StormProbe_RunsOnce_AndReportsAvailabilityOrAReason()
    {
        using var engine = NativeTestEnvironment.CreateEngine();
        NativeTestEnvironment.RequireNative(engine);

        var first = engine.ProbeStormAsync(TestContext.Current.CancellationToken);
        var second = engine.ProbeStormAsync(TestContext.Current.CancellationToken);
        var caps = await first;

        Assert.Same(caps, await second);
        Assert.True(caps.NativeUsdAvailable);
        Assert.True(caps.StormAvailable || !string.IsNullOrWhiteSpace(caps.Reason));
        Assert.Equal(caps.StormAvailable, engine.Capabilities.StormAvailable);
    }

    [Fact]
    public async Task Imports_OpenWithoutTheNativeEngine_AndSessionsBelongToTheirEngine()
    {
        using var temp = new TempDirectory();
        var path = temp.Write("cube.stl", Fixtures.StlAsciiCube());
        using var engine = NativeTestEnvironment.CreateEngine();
        using var other = NativeTestEnvironment.CreateEngine();

        var document = await engine.OpenAsync(new FileDocumentSource(path), DocumentOpenOptions.Default, TestContext.Current.CancellationToken);
        var session = (Scene3DSession)engine.GetSession(document);

        Assert.False(session.IsNative);
        Assert.Equal(12, session.Snapshot.TriangleCount);
        Assert.Equal(Format3D.Stl, Assert.IsType<Scene3DState>(document.Payload).SourceFormat);
        Assert.Throws<ArgumentException>(() => other.GetSession(document));
        await document.DisposeAsync();
        Assert.Throws<ArgumentException>(() => engine.GetSession(document));
    }

    [Fact]
    public async Task StreamSources_AreSniffed_WhenTheNameHasNoExtension()
    {
        using var engine = NativeTestEnvironment.CreateEngine();
        await using var stream = new MemoryStream(Fixtures.StlBinary(Fixtures.CubeTriangles()));

        var document = await engine.OpenAsync(new StreamDocumentSource(stream, "pasted"), DocumentOpenOptions.Default, TestContext.Current.CancellationToken);

        Assert.Equal(12, engine.GetSession(document).Snapshot.TriangleCount);
        await document.DisposeAsync();
    }
}

[Collection(NativeCollection.Name)] // reads the working folders of this process, which the other tests of the collection create too
public sealed class StreamDocumentTests
{
    [Fact]
    public async Task UsdFromAStream_LeavesNoCopyBehind()
    {
        using var engine = NativeTestEnvironment.CreateEngine();
        NativeTestEnvironment.RequireNative(engine);
        var root = Path.Combine(Path.GetTempPath(), "PreviewClone", "scene3d");
        var marker = Guid.NewGuid().ToString("N");
        var content = Encoding.UTF8.GetBytes("#usda 1.0\ndef Cube \"C" + marker + "\"\n{\n}\n");
        string[] Copies() => Directory.Exists(root)
            ? [.. Directory.EnumerateFiles(root, "document*", SearchOption.AllDirectories).Where(f => File.ReadAllText(f).Contains(marker, StringComparison.Ordinal))]
            : [];

        var document = await engine.OpenAsync(new StreamDocumentSource(new MemoryStream(content), "pasted"), DocumentOpenOptions.Default, TestContext.Current.CancellationToken);
        Assert.NotEmpty(engine.GetSession(document).Snapshot.Meshes);
        Assert.EndsWith(".usda", Assert.Single(Copies()), StringComparison.Ordinal);
        await document.DisposeAsync();
        Assert.Empty(Copies());

        await Assert.ThrowsAnyAsync<Exception>(() => engine.OpenAsync(new StreamDocumentSource(new MemoryStream([.. content, .. "}}}"u8]), "broken.usda"), DocumentOpenOptions.Default, TestContext.Current.CancellationToken));
        Assert.Empty(Copies());
    }
}

public sealed class DamagedDocumentTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CratesThatBreakTheNativeReader_AreRefused_AndOtherDocumentsKeepWorking()
    {
        // The single damaged bytes of native/Preview3DEngine/tests/hardening.cpp (same scene, same crate): opened in this
        // process they fault, or never stop allocating.
        using var temp = new TempDirectory();
        using var engine = new Scene3DEngine(new Scene3DEngineOptions { NativeDirectory = NativeTestEnvironment.NativeDirectory, DocumentCheckTimeLimit = TimeSpan.FromSeconds(10) });
        NativeTestEnvironment.RequireNative(engine);
        var scene = UsdFixtures.SkelUsda;
        var (document, session) = await NativeTestEnvironment.OpenAsync(engine, temp.Write("rig.usda", scene[..scene.IndexOf("    def Xform \"Static\"", StringComparison.Ordinal)] + "}\n"));
        await using var _ = document;
        var crate = temp.File("rig.usdc");
        await session.ExportUsdAsync(crate, new UsdExportOptions(UsdFileFormat.Usdc), Ct);
        var intact = await File.ReadAllBytesAsync(crate, Ct);

        var refused = 0;
        var outcomes = new List<string>();
        foreach (var (offset, value) in new[] { (0x58, 5), (0x62, 93) })
        {
            var bytes = (byte[])intact.Clone();
            bytes[offset] = (byte)value;
            var path = temp.Write($"damaged-{offset:X}.usdc", bytes);
            var ex = await Record.ExceptionAsync(async () =>
            {
                var (opened, _) = await NativeTestEnvironment.OpenAsync(engine, path);
                await opened.DisposeAsync();
            });
            outcomes.Add($"0x{offset:X}: {ex?.Message ?? "opened"}");
            if (ex is InvalidDataException && ex.Message.Contains("makes the 3D engine fail", StringComparison.Ordinal))
            {
                refused++;
            }
        }

        Assert.True(refused == 2, $"only {refused} of 2 damaged files were stopped by the check: {string.Join(" | ", outcomes)} ({intact.Length} bytes)");

        var greedy = (byte[])intact.Clone();
        greedy[0x29D] = 106;
        var tooLarge = await Assert.ThrowsAsync<InvalidDataException>(() => DocumentCheck.RunAsync(
            NativeTestEnvironment.NativeDirectory!, temp.Write("greedy.usdc", greedy), TimeSpan.FromSeconds(60), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, Ct, memoryLimitMegabytes: 2048));
        Assert.Contains("memory", tooLarge.Message, StringComparison.Ordinal);

        // The engine in this process is unharmed.
        await session.SetTimeAsync(1, Ct);
        var (copy, copySession) = await NativeTestEnvironment.OpenAsync(engine, crate);
        await using var __ = copy;
        Assert.NotEmpty(copySession.Snapshot.Meshes);
    }

    [Fact]
    public async Task Check_CanBeCancelled_AndAMissingHelperFailsClosed()
    {
        using var temp = new TempDirectory();
        using var engine = NativeTestEnvironment.CreateEngine();
        NativeTestEnvironment.RequireNative(engine);
        var path = UsdFixtures.WriteScene(temp);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var log = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DocumentCheck.RunAsync(NativeTestEnvironment.NativeDirectory!, path, TimeSpan.FromSeconds(30), log, cancelled.Token));
        await Assert.ThrowsAsync<Scene3DNativeException>(() => DocumentCheck.RunAsync(temp.Path, path, TimeSpan.FromSeconds(30), log, Ct));
        await DocumentCheck.RunAsync(NativeTestEnvironment.NativeDirectory!, path, TimeSpan.FromSeconds(60), log, Ct);
        Assert.Throws<ArgumentOutOfRangeException>(() => new Scene3DEngineOptions { DocumentCheckTimeLimit = TimeSpan.Zero });
    }
}

public sealed class StormProjectionTests
{
    [Fact]
    public void ToGlProjection_KeepsTheFrustumAndMapsNearFarToMinusOneOne()
    {
        var reverseZ = ReverseZProjection.PerspectiveOffCenter(-0.3f, 0.5f, -0.2f, 0.4f, 0.5f, 100f);
        var gl = Scene3DSession.ToGlProjection(reverseZ, 0.5f, 100f);

        foreach (var point in new[] { new Vector3(1, 2, -3), new Vector3(-4, 0.5f, -50), new Vector3(0, 0, -0.5f), new Vector3(7, -7, -100) })
        {
            var a = Vector4.Transform(new Vector4(point, 1), reverseZ);
            var b = Vector4.Transform(new Vector4(point, 1), gl);
            Assert.Equal(a.X / a.W, b.X / b.W, 4);
            Assert.Equal(a.Y / a.W, b.Y / b.W, 4);
        }

        Assert.Equal(-1f, Ndcz(gl, -0.5f), 4);
        Assert.Equal(1f, Ndcz(gl, -100f), 3);
        Assert.Equal(-1f, Ndcz(Scene3DSession.ToGlProjection(reverseZ, 0.5f, float.PositiveInfinity), -0.5f), 4);
        AssertNear(Scene3DSession.GlPerspective(0.8f, 1.5f, 0.1f, 1000f), Scene3DSession.ToGlProjection(ReverseZProjection.Perspective(0.8f, 1.5f, 0.1f, 1000f), 0.1f, 1000f));
        Assert.Throws<ArgumentOutOfRangeException>(() => Scene3DSession.ToGlProjection(reverseZ, 2f, 1f));
    }

    private static float Ndcz(Matrix4x4 projection, float viewZ)
    {
        var clip = Vector4.Transform(new Vector4(0, 0, viewZ, 1), projection);
        return clip.Z / clip.W;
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
}
