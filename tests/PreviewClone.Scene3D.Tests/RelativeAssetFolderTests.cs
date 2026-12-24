using System.Text;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Documents;
using PreviewClone.Scene3D.Native;

namespace PreviewClone.Scene3D.Tests;

/// <summary>
/// <see cref="DocumentOpenOptions.RelativeAssetFolder"/>: a copy of a scene opened from a temporary folder (a Version History
/// preview) finds the textures and layers stored next to the original, without writing into that folder and without opening
/// anything the asset guard refuses.
/// </summary>
[Collection(NativeCollection.Name)]
public sealed class RelativeAssetFolderTests
{
    private const string Scene = """
        #usda 1.0
        (
            defaultPrim = "World"
            subLayers = [@./layers/extra.usda@]
        )

        def Xform "World"
        {
            # a comment with @an @unbalanced sign and a "quote
            custom string note = "mail@example.com @./textures/not-an-asset.png@"
            def Mesh "Quad" (prepend apiSchemas = ["MaterialBindingAPI"])
            {
                int[] faceVertexCounts = [4]
                int[] faceVertexIndices = [0, 1, 2, 3]
                point3f[] points = [(0, 0, 0), (1, 0, 0), (1, 1, 0), (0, 1, 0)]
                texCoord2f[] primvars:st = [(0, 0), (1, 0), (1, 1), (0, 1)] (interpolation = "vertex")
                uniform token subdivisionScheme = "none"
                rel material:binding = </World/Mat>
            }

            def Material "Mat"
            {
                token outputs:surface.connect = </World/Mat/Surface.outputs:surface>
                def Shader "Surface"
                {
                    uniform token info:id = "UsdPreviewSurface"
                    color3f inputs:diffuseColor.connect = </World/Mat/Tex.outputs:rgb>
                    token outputs:surface
                }

                def Shader "Tex"
                {
                    uniform token info:id = "UsdUVTexture"
                    asset inputs:file = TEXTURE
                    float2 inputs:st.connect = </World/Mat/Reader.outputs:result>
                    float3 outputs:rgb
                }

                def Shader "Reader"
                {
                    uniform token info:id = "UsdPrimvarReader_float2"
                    string inputs:varname = "st"
                    float2 outputs:result
                }
            }
        }
        """;

    private const string Layer = """
        #usda 1.0

        def Xform "FromLayer"
        {
            def Cube "Box"
            {
                double size = 2
            }
        }
        """;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("textures/wood.png")]
    [InlineData("./textures/wood.png")]
    [InlineData("../shared/wood.png")]
    public async Task TextScene_FindsTexturesAndLayersOfTheRealFolder(string texture)
    {
        using var temp = new TempDirectory();
        using var engine = NativeTestEnvironment.CreateEngine();
        NativeTestEnvironment.RequireNative(engine);
        var (home, version) = Arrange(temp, texture);
        var before = Listing(temp.File("home"));

        var plain = await OpenAsync(engine, version, null);
        await using (plain.Document)
        {
            Assert.Empty(Textures(plain.Session)); // what the preview showed until now
            Assert.DoesNotContain(plain.Session.Snapshot.Meshes, m => m.PrimPath == "/FromLayer/Box");
            Assert.Empty(plain.Session.ExternalFiles);
        }

        var (document, session) = await OpenAsync(engine, version, home);
        await using (document)
        {
            Assert.Equal(PersistenceMode.ReadOnly, document.PersistenceMode);
            var image = Assert.Single(Textures(session));
            Assert.Equal(File.ReadAllBytes(Path.GetFullPath(Path.Combine(home, texture))), image);
            Assert.Contains(session.Snapshot.Meshes, m => m.PrimPath == "/FromLayer/Box");
            Assert.Empty(session.Warnings);
            Assert.Equal(
                [Path.Combine(home, "layers", "extra.usda"), Path.GetFullPath(Path.Combine(home, texture))],
                session.ExternalFiles.Order(StringComparer.OrdinalIgnoreCase),
                StringComparer.OrdinalIgnoreCase);
        }

        Assert.Equal(before, Listing(temp.File("home"))); // nothing written next to the document
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(version)!)); // nor next to the version
    }

    [Fact]
    public async Task BinaryScene_FindsRelativeTextures_AndKeepsAbsolutePaths()
    {
        using var temp = new TempDirectory();
        using var engine = NativeTestEnvironment.CreateEngine();
        NativeTestEnvironment.RequireNative(engine);
        var (home, _) = Arrange(temp, "../shared/wood.png");
        var absolute = Path.GetFullPath(temp.Write("elsewhere/sky.png", Fixtures.Png(3, 3)));

        // The version as a crate file: relative and absolute paths are stored binary.
        var source = temp.Write("home/scenes/doc.usda", Scene.Replace("TEXTURE", "@../shared/wood.png@", StringComparison.Ordinal)
            + $"\n\ndef DomeLight \"Sky\"\n{{\n    asset inputs:texture:file = @{absolute.Replace('\\', '/')}@\n}}\n");
        var crate = temp.File("home/scenes/doc.usdc");
        var (original, live) = await NativeTestEnvironment.OpenAsync(engine, source);
        await using (original)
        {
            await live.ExportUsdAsync(crate, new UsdExportOptions(UsdFileFormat.Usdc, Flatten: false), Ct);
        }

        var version = temp.File("versions/abc/doc.usdc");
        Directory.CreateDirectory(Path.GetDirectoryName(version)!);
        File.Move(crate, version);

        var (document, session) = await OpenAsync(engine, version, home);
        await using (document)
        {
            Assert.Equal(2, Textures(session).Count);
            Assert.Contains(session.Snapshot.Meshes, m => m.PrimPath == "/FromLayer/Box");
            Assert.Contains(absolute, session.ExternalFiles, StringComparer.OrdinalIgnoreCase);
            Assert.Contains(temp.File(Path.Combine("home", "shared", "wood.png")), session.ExternalFiles, StringComparer.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData("./textures/a.png", "C:/docs/textures/a.png", true)]
    [InlineData("../shared/a.png", "C:/shared/a.png", true)]
    [InlineData("../p.usdz[b.png]", "C:/p.usdz[b.png]", true)]
    [InlineData("../../../../elsewhere/sky.png", "C:/elsewhere/sky.png", false)] // the export made C:/elsewhere/sky.png relative
    [InlineData("D:/other/a.png", null, false)]
    [InlineData("//server/share/a.png", null, false)]
    [InlineData("http://server/a.png", null, false)]
    public void PathsOfAnExportedBinaryLayer_AreMappedBack(string exported, string? expected, bool relative)
    {
        Assert.Equal(expected, Scene3DEngine.MapExportedPath(exported, @"C:\work\1\d\d", @"C:\work\1", @"C:\docs", out var wasRelative));
        Assert.Equal(relative, wasRelative);
    }

    [Fact]
    public async Task RefusedPathsStayRefused_AndMissingFilesOnlyWarn()
    {
        using var temp = new TempDirectory();
        using var engine = NativeTestEnvironment.CreateEngine();
        NativeTestEnvironment.RequireNative(engine);
        foreach (var refused in new[] { "//server.invalid/share/wood.png", @"\\server.invalid\share\wood.png", @"\\.\pipe\wood", @"\\?\UNC\server.invalid\share\wood.png", "http://server.invalid/wood.png", "file://server.invalid/wood.png" })
        {
            var (home, version) = Arrange(temp, refused, name: Guid.NewGuid().ToString("N"));
            var (document, session) = await OpenAsync(engine, version, home);
            await using (document)
            {
                Assert.Empty(Textures(session));
                Assert.NotEmpty(session.Warnings);
                Assert.DoesNotContain(session.ExternalFiles, f => f.EndsWith("wood.png", StringComparison.OrdinalIgnoreCase));
                Assert.Contains(session.Snapshot.Meshes, m => m.PrimPath == "/FromLayer/Box"); // the local layer is still found
            }
        }

        var (missingHome, missingVersion) = Arrange(temp, "./textures/gone.png", name: "missing");
        var (missingDocument, missingSession) = await OpenAsync(engine, missingVersion, missingHome);
        await using (missingDocument)
        {
            Assert.Empty(Textures(missingSession));
            Assert.Contains(missingSession.Warnings, w => w.Contains("gone.png", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData(@"\\server.invalid\share\docs")]
    [InlineData(@"\\.\pipe\docs")]
    [InlineData(@"\\?\UNC\server.invalid\share")]
    public async Task ARemoteOrDeviceFolder_IsNotUsed(string folder)
    {
        using var temp = new TempDirectory();
        using var engine = NativeTestEnvironment.CreateEngine();
        NativeTestEnvironment.RequireNative(engine);
        var (_, version) = Arrange(temp, "./textures/wood.png");

        var (document, session) = await OpenAsync(engine, version, folder);

        await using (document)
        {
            Assert.Contains(session.Snapshot.Meshes, m => m.PrimPath == "/World/Quad");
            Assert.Empty(session.ExternalFiles);
        }
    }

    [Fact]
    public async Task ADamagedCurrentLayer_DoesNotHideTheVersion()
    {
        using var temp = new TempDirectory();
        using var engine = NativeTestEnvironment.CreateEngine();
        NativeTestEnvironment.RequireNative(engine);
        var (home, version) = Arrange(temp, "./textures/wood.png");
        File.WriteAllText(Path.Combine(home, "layers", "extra.usda"), "#usda 1.0\ndef Cube {{{ not usd");

        var (document, session) = await OpenAsync(engine, version, home);

        await using (document)
        {
            Assert.Contains(session.Snapshot.Meshes, m => m.PrimPath == "/World/Quad");
        }
    }

    [Fact]
    public async Task ClosingTheDocument_DeletesTheWorkingCopy_AndSavingNeedsReadOnly()
    {
        using var temp = new TempDirectory();
        using var engine = NativeTestEnvironment.CreateEngine();
        NativeTestEnvironment.RequireNative(engine);
        var (home, version) = Arrange(temp, "./textures/wood.png");
        var (document, session) = await OpenAsync(engine, version, home);
        Assert.False(session.CanReloadFromDisk);
        var work = Assert.Single(WorkingFoldersFor(home));

        await document.DisposeAsync();

        Assert.False(Directory.Exists(work));
        await Assert.ThrowsAsync<ArgumentException>(() => engine.OpenAsync(new FileDocumentSource(version), new DocumentOpenOptions { RelativeAssetFolder = home }, Ct));
    }

    [Theory]
    [InlineData("@./a.png@", "@C:/docs/a.png@")]
    [InlineData("@a b/ü.png@", "@C:/docs/a b/ü.png@")]
    [InlineData("@../x/a.usd@</P>", "@C:/x/a.usd@</P>")]
    [InlineData(@"@sub\a.png@", "@C:/docs/sub/a.png@")]
    [InlineData("@t.<UDIM>.png@", "@C:/docs/t.<UDIM>.png@")]
    [InlineData("@p.usdz[in/a.png]@", "@C:/docs/p.usdz[in/a.png]@")]
    [InlineData("@l.usda:SDF_FORMAT_ARGS:a=b@", "@C:/docs/l.usda:SDF_FORMAT_ARGS:a=b@")]
    [InlineData("@@@a@b.png@@@", "@@@C:/docs/a@b.png@@@")]
    [InlineData("[@a.png@, @@, @b.png@]", "[@C:/docs/a.png@, @@, @C:/docs/b.png@]")]
    [InlineData("@/abs/a.png@ @C:/abs/a.png@ @//s/a.png@ @http://h/a.png@ @anon:0x1@", null)]
    [InlineData("\"@a.png@\" '@b.png@' \"esc\\\"@c.png@\"", null)]
    [InlineData("\"\"\"many\n\"lines\" @a.png@\n\"\"\"", null)]
    [InlineData("# @a.png@\n// @b.png@\n/* @c.png@\n */", null)]
    [InlineData("@NUL@", null)]
    [InlineData("\"\" @a.png@ ''", "\"\" @C:/docs/a.png@ ''")]
    public void Rewriter_ChangesOnlyRelativeAssetPaths(string text, string? expected)
    {
        var folder = UsdaAssetPathRewriter.NormalizeFolder(@"C:\docs");
        Assert.NotNull(folder);
        using var source = new MemoryStream(Encoding.UTF8.GetBytes(text));
        using var target = new MemoryStream();

        var count = UsdaAssetPathRewriter.Rewrite(source, target, p => UsdaAssetPathRewriter.MakeAbsolute(p, folder), Ct);

        Assert.Equal(expected ?? text, Encoding.UTF8.GetString(target.ToArray()));
        Assert.Equal(expected is not null, count > 0);
    }

    [Fact]
    public void Rewriter_KeepsTokensThatCrossItsBuffer()
    {
        for (var padding = (64 * 1024) - 12; padding < (64 * 1024) + 4; padding++)
        {
            var text = new string(' ', padding) + "@@@./a.png@@@ \"\"\"@b.png@\"\"\" @c.png@";
            using var target = new MemoryStream();
            UsdaAssetPathRewriter.Rewrite(new MemoryStream(Encoding.UTF8.GetBytes(text)), target, p => UsdaAssetPathRewriter.MakeAbsolute(p, @"C:\docs"), Ct);
            Assert.Equal(new string(' ', padding) + "@C:/docs/a.png@ \"\"\"@b.png@\"\"\" @C:/docs/c.png@", Encoding.UTF8.GetString(target.ToArray()));
        }
    }

    [Theory]
    [InlineData(@"C:\docs\", @"C:\docs")]
    [InlineData(@"\\?\C:\docs", @"C:\docs")]
    [InlineData("C:/docs/../x", @"C:\x")]
    [InlineData(@"\\server\share", null)]
    [InlineData("//server/share", null)]
    [InlineData(@"\\.\pipe\x", null)]
    [InlineData(@"\\?\UNC\server\share", null)]
    [InlineData("docs", null)]
    [InlineData("", null)]
    public void NormalizeFolder_AcceptsLocalFoldersOnly(string folder, string? expected)
        => Assert.Equal(expected, UsdaAssetPathRewriter.NormalizeFolder(folder));

    /// <summary>Writes the document's folder and a version of it in a folder of its own.</summary>
    private static (string Home, string Version) Arrange(TempDirectory temp, string texture, string name = "abc")
    {
        temp.Write("home/scenes/layers/extra.usda", Layer);
        temp.Write("home/scenes/textures/wood.png", Fixtures.Png(4, 2));
        temp.Write("home/shared/wood.png", Fixtures.Png(2, 4));
        temp.Write("home/scenes/doc.usda", "#usda 1.0\n"); // the current document may look quite different
        var version = temp.Write($"versions/{name}/doc.usda", Scene.Replace("TEXTURE", $"@{texture}@", StringComparison.Ordinal));
        return (temp.File(Path.Combine("home", "scenes")), version);
    }

    private static async Task<(PreviewDocument Document, IScene3DSession Session)> OpenAsync(Scene3DEngine engine, string path, string? folder)
    {
        var options = new DocumentOpenOptions(null, PersistenceMode.ReadOnly) { RelativeAssetFolder = folder };
        var document = await engine.OpenAsync(new FileDocumentSource(path), options, Ct);
        return (document, engine.GetSession(document));
    }

    private static List<byte[]> Textures(IScene3DSession session)
        => [.. session.Snapshot.Materials.Select(m => m.BaseColorTexture).Concat(session.Snapshot.Lights.Select(l => l.DomeTexture))
            .Where(t => t is not null).Select(t => t!.LoadBytes().ToArray())];

    private static string[] Listing(string folder)
        => [.. Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).Select(f => $"{f}|{new FileInfo(f).Length}|{File.GetLastWriteTimeUtc(f).Ticks}")];

    /// <summary>The working folders whose scene points into <paramref name="home"/> (other test classes have theirs open too).</summary>
    private static string[] WorkingFoldersFor(string home)
    {
        var marker = home.Replace('\\', '/');
        return [.. Directory.GetDirectories(Scene3DTempFolders.Root, $"{Environment.ProcessId}-*").Where(PointsHome)];

        bool PointsHome(string folder)
        {
            try
            {
                using var stream = new FileStream(Path.Combine(folder, "document.usda"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd().Contains(marker, StringComparison.OrdinalIgnoreCase);
            }
            catch (IOException)
            {
                return false; // no such file, or the folder of a scene that was just closed
            }
        }
    }
}
