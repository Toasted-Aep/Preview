using Microsoft.Extensions.DependencyInjection;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Scene3D;
using PreviewClone.Scene3D.Export;

namespace PreviewClone.Scene3D.Tests.Export;

/// <summary>USD, still-image, sequence and PDF exports (M4-DESIGN §9), each verified by reading the result back.</summary>
public sealed class UsdAndImageExportTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task UsdaExport_ReopensWithTheSamePrims()
    {
        using var temp = new TempDirectory();
        var (engine, document, session) = await ExportTestSupport.OpenSceneAsync(temp);
        using var _ = engine;
        var service = ExportTestSupport.CreateService(new FakeRendererFactory(), engine);
        var output = Path.Combine(temp.Path, "out", "copy.usda");

        var result = await service.ExportUsdAsync(session, output, new UsdExportOptions(UsdFileFormat.Usda), Ct);
        var expected = session.Snapshot.Prims.Select(p => p.Path).Order(StringComparer.Ordinal).ToArray();
        await document.DisposeAsync();

        Assert.Equal(output, result.OutputPath);
        Assert.Empty(result.Warnings);
        Assert.StartsWith("#usda", await File.ReadAllTextAsync(output, Ct), StringComparison.Ordinal);
        var (copy, copySession) = await NativeTestEnvironment.OpenAsync(engine, output);
        await using (copy)
        {
            Assert.Equal(expected, copySession.Snapshot.Prims.Select(p => p.Path).Order(StringComparer.Ordinal).ToArray());
            Assert.Equal(2, copySession.Snapshot.Cameras.Count);
        }
    }

    [Fact]
    public async Task Usdz_WithAMissingTexture_IsWrittenWithoutIt_AndNamesTheFile()
    {
        using var temp = new TempDirectory();
        const string material = """
                def Material "Paint"
                {
                    token outputs:surface.connect = </World/Paint/Surface.outputs:surface>
                    def Shader "Surface"
                    {
                        uniform token info:id = "UsdPreviewSurface"
                        color3f inputs:diffuseColor.connect = </World/Paint/Map.outputs:rgb>
                        token outputs:surface
                    }

                    def Shader "Map"
                    {
                        uniform token info:id = "UsdUVTexture"
                        asset inputs:file = @./textures/lost.png@
                        float3 outputs:rgb
                    }
                }
            }
            """;
        var scene = ExportTestSupport.SceneUsda.TrimEnd();
        var (engine, document, session) = await ExportTestSupport.OpenSceneAsync(temp, scene[..^1] + material);
        using var _ = engine;
        await using var __ = document;
        var service = ExportTestSupport.CreateService(new FakeRendererFactory(), engine);
        const string expected = "Export left out 1 missing file: lost.png.";

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var result = await service.ExportUsdAsync(session, temp.File("pack.usdz"), new UsdExportOptions(UsdFileFormat.Usdz), Ct);
            Assert.Equal([expected], result.Warnings); // the second export says so too
        }

        await session.SaveAsAsync(temp.File("saved.usdz"), new UsdSaveOptions(UsdFileFormat.Usdz), Ct);
        Assert.Contains(expected, session.Warnings);
        foreach (var name in (string[])["pack.usdz", "saved.usdz"])
        {
            var (copy, copySession) = await NativeTestEnvironment.OpenAsync(engine, temp.File(name));
            await using (copy)
            {
                Assert.Contains(copySession.Snapshot.Meshes, m => m.PrimPath == "/World/Mover/Box");
            }
        }
    }

    [Fact]
    public async Task UsdzExport_UnpackToFolder_ListsTheFolderAndReopens()
    {
        using var temp = new TempDirectory();
        var (engine, document, session) = await ExportTestSupport.OpenSceneAsync(temp);
        using var _ = engine;
        await using var __ = document;
        var service = ExportTestSupport.CreateService(new FakeRendererFactory(), engine);
        var output = temp.File("pack.usdz");

        var result = await service.ExportUsdAsync(session, output, new UsdExportOptions(UsdFileFormat.Usdz, UnpackToFolder: true), Ct);

        Assert.Equal([output, temp.File("pack")], result.Files);
        Assert.NotEmpty(Directory.GetFiles(temp.File("pack"), "*.usd*", SearchOption.AllDirectories));
        Assert.True(result.BytesWritten > new FileInfo(output).Length);
        var (copy, copySession) = await NativeTestEnvironment.OpenAsync(engine, output);
        await using (copy)
        {
            Assert.Contains(copySession.Snapshot.Meshes, m => m.PrimPath == "/World/Mover/Box");
        }
    }

    [Fact]
    public async Task UsdExport_OfAPlySplatSource_CarriesTheNonStandardConversionWarning()
    {
        using var temp = new TempDirectory();
        using var engine = NativeTestEnvironment.CreateEngine();
        NativeTestEnvironment.RequireNative(engine);
        var (document, session) = await NativeTestEnvironment.OpenAsync(engine, temp.Write("splats.ply", Fixtures.PlySplats(16, 0)));
        await using var _ = document;
        var service = ExportTestSupport.CreateService(new FakeRendererFactory(), engine);

        Assert.Equal(Scene3DEditPolicy.NonStandardSplatConversionWarning, service.GetUsdConversionWarning(session));
        var result = await service.ExportUsdAsync(session, temp.File("splats.usda"), new UsdExportOptions(UsdFileFormat.Usda), Ct);

        Assert.Equal([Scene3DEditPolicy.NonStandardSplatConversionWarning], result.Warnings);
        Assert.True(File.Exists(temp.File("splats.usda")));
    }

    [Fact]
    public async Task PngExport_DecodesAtTheRequestedSize_WithTransparentBackground_AndRestoresNothingWhenTimeIsUnchanged()
    {
        using var temp = new TempDirectory();
        var (engine, document, session) = await ExportTestSupport.OpenSceneAsync(temp);
        using var _ = engine;
        await using var __ = document;
        var factory = new FakeRendererFactory();
        var service = ExportTestSupport.CreateService(factory, engine);
        var render = new Scene3DRenderSettings(ExportTestSupport.FrontCamera(), 64, 40) { TransparentBackground = true };
        var output = temp.File("still.png");

        var result = await service.ExportImageAsync(session, output, new Scene3DImageExportOptions(WellKnownFormatIds.Png, render), null, Ct);

        var renderer = Assert.Single(factory.Created);
        Assert.True(renderer.IsDisposed);
        var request = Assert.Single(renderer.Requests);
        Assert.True(request.TransparentBackground);
        Assert.Equal(session.TimeCode, request.TimeCode);
        Assert.Empty(result.Warnings);
        Assert.Equal([output], result.Files);
        Assert.Empty(Directory.GetFiles(temp.Path, "~*"));
        await using var stream = File.OpenRead(output);
        var decoded = await ExportTestSupport.Codecs.DecodeAsync(stream, null, Ct);
        var frame = ExportTestSupport.ToBgra(decoded.Frames[0]);
        Assert.Equal((64, 40), (frame.Width, frame.Height));
        Assert.True(decoded.HasAlpha);
        ExportTestSupport.AssertColor(frame, 10, 5, FakeRenderer.TopColor(request), 2);
        Assert.Equal(0, frame.GetPixel(10, 35)[3]);
    }

    [Fact]
    public async Task JpegExport_IgnoresTransparencyWithAWarning_AndFollowsTheSceneCamera()
    {
        using var temp = new TempDirectory();
        var (engine, document, session) = await ExportTestSupport.OpenSceneAsync(temp);
        using var _ = engine;
        await using var __ = document;
        var factory = new FakeRendererFactory();
        var service = ExportTestSupport.CreateService(factory, engine);
        var render = Scene3DRenderSettings.FromSceneCamera(session.Snapshot, "/World/Cam", session.TimeCode) with { Width = 48, Height = 32, TransparentBackground = true };

        var result = await service.ExportImageAsync(session, temp.File("still.jpg"), new Scene3DImageExportOptions(WellKnownFormatIds.Jpeg, render), null, Ct);

        Assert.Contains(result.Warnings, w => w.Contains("no transparency", StringComparison.Ordinal));
        var request = Assert.Single(factory.Created[0].Requests);
        Assert.False(request.TransparentBackground);
        Assert.Equal(12f, request.Camera.Position.Z, 3);
        await using var stream = File.OpenRead(temp.File("still.jpg"));
        var decoded = await ExportTestSupport.Codecs.DecodeAsync(stream, WellKnownFormatIds.Jpeg, Ct);
        Assert.Equal(48, decoded.Frames[0].Width);
    }

    [Fact]
    public async Task ExrExport_RequestsHalfFloatAndKeepsValuesAboveOne()
    {
        var service = ExportTestSupport.CreateService(new FakeRendererFactory());
        if (!service.GetImageFormatAvailability(WellKnownFormatIds.OpenExr).IsAvailable)
        {
            Assert.Skip("OpenEXR encoding is not available here: " + service.GetImageFormatAvailability(WellKnownFormatIds.OpenExr).Reason);
        }

        using var temp = new TempDirectory();
        var (engine, document, session) = await ExportTestSupport.OpenSceneAsync(temp);
        using var _ = engine;
        await using var __ = document;
        var factory = new FakeRendererFactory();
        service = ExportTestSupport.CreateService(factory, engine);

        await service.ExportImageAsync(session, temp.File("hdr.exr"), new Scene3DImageExportOptions(WellKnownFormatIds.OpenExr, new Scene3DRenderSettings(ExportTestSupport.FrontCamera(), 32, 16)), null, Ct);

        Assert.Equal(PixelFormatKind.Rgba16Float, factory.Created[0].Requests[0].OutputFormat);
        await using var stream = File.OpenRead(temp.File("hdr.exr"));
        var decoded = await ExportTestSupport.Codecs.DecodeAsync(stream, WellKnownFormatIds.OpenExr, Ct);
        Assert.True(decoded.IsHdr, "The bottom half is 2.5 linear: the EXR must keep extended range.");
    }

    [Fact]
    public async Task ImageFormatAvailability_RejectsFormatsOutsideThe3DPage_AndNoRendererGivesAReason()
    {
        var service = new Scene3DExportService(null, ExportTestSupport.Codecs, null);

        Assert.Equal(["png", "jpeg", "heic", "tiff", "openexr"], service.StillImageFormats);
        Assert.False(service.GetImageFormatAvailability(WellKnownFormatIds.Gif).IsAvailable);
        Assert.True(service.GetImageFormatAvailability(WellKnownFormatIds.Png).IsAvailable);
        var image = service.GetAvailability(Scene3DExportTarget.Image);
        Assert.False(image.IsAvailable);
        Assert.Equal(Scene3DExportService.NoRendererReason, image.Reason);
        Assert.True(service.GetAvailability(Scene3DExportTarget.Usd).IsAvailable);
        Assert.False(new Scene3DExportService(new FakeRendererFactory(), ExportTestSupport.Codecs, null).GetAvailability(Scene3DExportTarget.Pdf).IsAvailable);
    }

    [Fact]
    public async Task Sequence_WritesNumberedFilesPerTimeCode_AndRestoresTheSessionTime()
    {
        using var temp = new TempDirectory();
        var (engine, document, session) = await ExportTestSupport.OpenSceneAsync(temp);
        using var _ = engine;
        await using var __ = document;
        await session.SetTimeAsync(2, Ct);
        var factory = new FakeRendererFactory();
        var service = ExportTestSupport.CreateService(factory, engine);
        var image = new Scene3DImageExportOptions(WellKnownFormatIds.Png, new Scene3DRenderSettings(ExportTestSupport.FrontCamera(), 32, 16));
        var progress = new List<Scene3DExportProgress>();

        var result = await service.ExportImageSequenceAsync(session, temp.File("seq/shot.png"), new Scene3DSequenceExportOptions(image, 0, 10, 5), new SyncProgress<Scene3DExportProgress>(progress.Add), Ct);

        Assert.Equal(["shot_0001.png", "shot_0002.png", "shot_0003.png"], result.Files.Select(Path.GetFileName).ToArray());
        Assert.Equal([0.0, 5.0, 10.0], factory.Created[0].Requests.Select(r => r.TimeCode).ToArray());
        Assert.Equal(3, result.FrameCount);
        Assert.Equal(new Scene3DExportProgress(3, 3), progress[^1]);
        Assert.Equal(2, session.TimeCode);

        // The Mover's translation is time-sampled: the renderer got a fresh snapshot per time code.
        var moverX = factory.Created[0].Scenes.Select(s => s.Transforms.GetWorld("/World/Mover", 0).Translation.X).ToArray();
        Assert.Contains(-2f, moverX);
        Assert.Contains(2f, moverX);
        await using var stream = File.OpenRead(result.Files[2]);
        var last = ExportTestSupport.ToBgra((await ExportTestSupport.Codecs.DecodeAsync(stream, null, Ct)).Frames[0]);
        ExportTestSupport.AssertColor(last, 4, 2, FakeRenderer.TopColor(factory.Created[0].Requests[2]), 2);
    }

    [Fact]
    public async Task Sequence_Cancellation_DeletesTheFilesAlreadyWritten()
    {
        using var temp = new TempDirectory();
        var (engine, document, session) = await ExportTestSupport.OpenSceneAsync(temp);
        using var _ = engine;
        await using var __ = document;
        var before = session.TimeCode;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var factory = new FakeRendererFactory
        {
            OnCreate = r => r.BeforeRender = (request, _) =>
            {
                if (request.TimeCode >= 2)
                {
                    cts.Cancel();
                }

                return Task.CompletedTask;
            },
        };
        var service = ExportTestSupport.CreateService(factory, engine);
        var image = new Scene3DImageExportOptions(WellKnownFormatIds.Png, new Scene3DRenderSettings(ExportTestSupport.FrontCamera(), 16, 16));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ExportImageSequenceAsync(session, temp.File("c/f.png"), new Scene3DSequenceExportOptions(image, 0, 10), null, cts.Token));

        Assert.Empty(Directory.GetFiles(temp.File("c")));
        Assert.Equal(before, session.TimeCode);
    }

    [Fact]
    public async Task Sequence_NeverTouchesExistingFiles_WithoutPermissionOrWhenItFails()
    {
        using var temp = new TempDirectory();
        var (engine, document, session) = await ExportTestSupport.OpenSceneAsync(temp);
        using var _ = engine;
        await using var __ = document;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var cancelAt = double.PositiveInfinity;
        var factory = new FakeRendererFactory
        {
            OnCreate = r => r.BeforeRender = (request, _) => request.TimeCode >= cancelAt ? cts.CancelAsync() : Task.CompletedTask,
        };
        var service = ExportTestSupport.CreateService(factory, engine);
        var image = new Scene3DImageExportOptions(WellKnownFormatIds.Png, new Scene3DRenderSettings(ExportTestSupport.FrontCamera(), 16, 16));
        var options = new Scene3DSequenceExportOptions(image, 0, 3);
        var template = temp.File(@"s\shot.png");
        var folder = temp.File("s");
        Directory.CreateDirectory(folder);
        string[] existing = [temp.File(@"s\shot_0001.png"), temp.File(@"s\shot_0003.png")];
        var unrelated = temp.File(@"s\shot_0009.png");
        foreach (var file in (string[])[.. existing, unrelated])
        {
            await File.WriteAllTextAsync(file, "holiday photo " + Path.GetFileName(file), Ct);
        }

        void AssertUntouched()
        {
            Assert.Equal([.. existing, unrelated], Directory.GetFileSystemEntries(folder).Order(StringComparer.Ordinal));
            Assert.All((string[])[.. existing, unrelated], f => Assert.Equal("holiday photo " + Path.GetFileName(f), File.ReadAllText(f)));
        }

        // Not allowed: refused before anything is rendered, naming the files.
        Assert.Equal(existing, ((IScene3DExportService)service).GetExistingSequenceFiles(template, options));
        var conflict = await Assert.ThrowsAsync<Scene3DExportConflictException>(() => service.ExportImageSequenceAsync(session, template, options, null, Ct));
        Assert.Equal(existing, conflict.Files);
        Assert.Empty(factory.Created);
        AssertUntouched();

        // Allowed, but one target cannot be replaced: everything goes back.
        options = options with { OverwriteExisting = true };
        await using (new FileStream(existing[1], FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await Assert.ThrowsAsync<IOException>(() => service.ExportImageSequenceAsync(session, template, options, null, Ct));
        }

        AssertUntouched();

        // Allowed, but cancelled in the middle.
        cancelAt = 2;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ExportImageSequenceAsync(session, template, options, null, cts.Token));
        AssertUntouched();

        cancelAt = double.PositiveInfinity;
        var result = await service.ExportImageSequenceAsync(session, template, options, null, Ct);
        Assert.Equal(4, result.FrameCount);
        Assert.Equal([.. result.Files, unrelated], Directory.GetFileSystemEntries(folder).Order(StringComparer.Ordinal));
        Assert.All(result.Files, f => Assert.Equal(0x89, File.ReadAllBytes(f)[0]));
        Assert.Equal("holiday photo shot_0009.png", await File.ReadAllTextAsync(unrelated, Ct));
    }

    [Fact]
    public void SequenceTimeCodes_IncludeTheEnd_AndRejectReversedOrHugeRanges()
    {
        var image = new Scene3DImageExportOptions(WellKnownFormatIds.Png, new Scene3DRenderSettings(ExportTestSupport.FrontCamera(), 8, 8));

        Assert.Equal([1.0, 1.5, 2.0], new Scene3DSequenceExportOptions(image, 1, 2, 0.5).GetTimeCodes());
        Assert.Equal([3.0], new Scene3DSequenceExportOptions(image, 3, 3).GetTimeCodes());
        Assert.Throws<ArgumentException>(() => new Scene3DSequenceExportOptions(image, 5, 1).GetTimeCodes());
        Assert.Throws<ArgumentException>(() => new Scene3DSequenceExportOptions(image, 0, 1e9).GetTimeCodes());
        Assert.Throws<ArgumentOutOfRangeException>(() => new Scene3DSequenceExportOptions(image, 0, 1, 0));
    }

    [Fact]
    public async Task PdfExport_RendersOnePageWithTheImageAspectRatio()
    {
        using var temp = new TempDirectory();
        var (engine, document, session) = await ExportTestSupport.OpenSceneAsync(temp);
        using var _ = engine;
        await using var __ = document;
        var factory = new FakeRendererFactory();
        var service = ExportTestSupport.CreateService(factory, engine);
        var output = temp.File("view.pdf");

        await service.ExportPdfAsync(session, output, new Scene3DPdfExportOptions(new Scene3DRenderSettings(ExportTestSupport.FrontCamera(), 96, 48)) { Dpi = 72 }, null, Ct);

        var pdf = await ExportTestSupport.OpenPdfAsync(output);
        await using var ___ = pdf;
        var handle = ExportTestSupport.PdfEngine.GetHandle(pdf);
        Assert.Equal(1, handle.PageCount);
        var page = ExportTestSupport.ToBgra(await handle.RenderAsync(PdfRenderRequest.ForDisplay(0, 1.0), Ct));
        Assert.Equal((96, 48), (page.Width, page.Height));
        ExportTestSupport.AssertColor(page, 48, 10, FakeRenderer.TopColor(factory.Created[0].Requests[0]), 6);
        ExportTestSupport.AssertColor(page, 48, 40, FakeRenderer.Bottom, 6);
    }

    [Fact]
    public void AddPreviewCloneScene3D_RegistersTheExportService()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IImageCodecRegistry>(ExportTestSupport.Codecs);
        services.AddPreviewCloneScene3D();
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });

        var service = provider.GetRequiredService<IScene3DExportService>();

        Assert.IsType<Scene3DExportService>(service);
        Assert.Equal(Scene3DExportService.NoRendererReason, service.GetAvailability(Scene3DExportTarget.Movie).Reason);
    }
}

/// <summary>An <see cref="IProgress{T}"/> that reports synchronously (no captured context).</summary>
internal sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}
