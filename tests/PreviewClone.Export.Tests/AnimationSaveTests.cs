using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Export;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Documents;
using PreviewClone.Imaging.Codecs;
using PreviewClone.Imaging.Commands;
using PreviewClone.Imaging.Engine;
using PreviewClone.Imaging.Transforms;
using PreviewClone.Overlay;

namespace PreviewClone.Export.Tests;

/// <summary>Animations keep their frames, transparency and repeat count through open, edit, Save, Revert and Export.</summary>
public sealed class AnimationSaveTests : IDisposable
{
    private readonly string _folder = TestDocs.NewFolder();
    private readonly ImageCodecRegistry _codecs = new();

    public void Dispose()
    {
        _codecs.Dispose();
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Theory]
    [InlineData("a.gif", WellKnownFormatIds.Gif, 3)]
    [InlineData("a.gif", WellKnownFormatIds.Gif, 1)]
    [InlineData("a.webp", WellKnownFormatIds.WebP, 4)]
    public async Task RotateAndSave_KeepsFramesTransparencyAndRepeatCount(string name, string formatId, int plays)
    {
        var path = await WriteAsync(name, formatId, plays, Square(0), Square(8), Square(16));
        var engine = new ImageEngine(_codecs, new OverlaySceneGraphFactory());
        await using var document = await engine.OpenAsync(new FileDocumentSource(path), DocumentOpenOptions.Default, default);
        Assert.Equal(plays, document.GetPayload<ImageDocState>().LoopCount);

        await document.UndoStack.ExecuteAsync(new ImageEditService(new ImageTransformService(), new AlphaGuardrail()).CreateRotate(document, 1));
        var persistence = new DocumentPersistenceService(_codecs, engines: [engine]);
        await persistence.SaveAsync(document, default);

        var saved = await DecodeAsync(path);
        Assert.Equal(plays, saved.LoopCount);
        Assert.Equal((8, 24, 3), (saved.Frames[0].Width, saved.Frames[0].Height, saved.Frames.Count));
        for (var frame = 0; frame < 3; frame++)
        {
            Assert.Equal(TimeSpan.FromMilliseconds(120), saved.Frames[frame].FrameDelay);
            for (var cell = 0; cell < 3; cell++)
            {
                Assert.Equal(cell == frame ? 255 : 0, saved.Frames[frame].GetPixel(4, (cell * 8) + 4)[3]);
            }
        }

        document.GetPayload<ImageDocState>().LoopCount = 9;
        await persistence.RevertAsync(document, default);
        Assert.Equal(plays, document.GetPayload<ImageDocState>().LoopCount);
    }

    [Fact]
    public async Task Export_AnimatedGifAsWebP_KeepsTheAnimation()
    {
        var path = await WriteAsync("a.gif", WellKnownFormatIds.Gif, 2, Square(0), Square(8), Square(16));
        await using var document = await new ImageEngine(_codecs, new OverlaySceneGraphFactory()).OpenAsync(new FileDocumentSource(path), DocumentOpenOptions.Default, default);
        var target = Path.Combine(_folder, "out.webp");

        Assert.True((await new ExportService(_codecs).ExportAsync(new ExportJobSpec(document, WellKnownFormatIds.WebP, target), null, default)).Succeeded);

        var saved = await DecodeAsync(target);
        Assert.Equal((3, 2), (saved.Frames.Count, saved.LoopCount));
        Assert.Equal([255, 0, 0], new[] { 4, 12, 20 }.Select(x => (int)saved.Frames[0].GetPixel(x, 4)[3]));
        Assert.Equal([0, 0, 255], new[] { 4, 12, 20 }.Select(x => (int)saved.Frames[2].GetPixel(x, 4)[3]));
    }

    [Fact]
    public async Task Export_PagesAsWebP_WritesTheActivePage_NotAnAnimation()
    {
        var pages = new[] { ImageFrameBuffer.CreateFilled(12, 8, 0, 0, 255, 255), ImageFrameBuffer.CreateFilled(8, 12, 255, 0, 0, 255) };
        var document = new PreviewDocument(new ImageDocState(pages) { SourceFormatId = WellKnownFormatIds.Tiff }, Path.Combine(_folder, "scan.tif"));
        document.ViewState.ActiveIndex = 1;
        var target = Path.Combine(_folder, "page.webp");

        Assert.True((await new ExportService(_codecs).ExportAsync(new ExportJobSpec(document, WellKnownFormatIds.WebP, target), null, default)).Succeeded);

        var saved = Assert.Single((await DecodeAsync(target)).Frames);
        Assert.Equal((8, 12), (saved.Width, saved.Height));
    }

    [Fact]
    public async Task SaveAs_PagesAsWebP_IsRefusedInsteadOfDroppingPages()
    {
        var pages = new[] { ImageFrameBuffer.CreateFilled(12, 8, 0, 0, 255, 255), ImageFrameBuffer.CreateFilled(8, 12, 255, 0, 0, 255) };
        var document = new PreviewDocument(new ImageDocState(pages) { SourceFormatId = WellKnownFormatIds.Tiff }, Path.Combine(_folder, "scan.tif"));
        var target = Path.Combine(_folder, "pages.webp");

        await Assert.ThrowsAsync<NotSupportedException>(() => new DocumentPersistenceService(_codecs).SaveAsAsync(document, target, default));
        Assert.False(File.Exists(target));
    }

    [Fact]
    public async Task Export_PdfPagesAsWebP_WritesOneFilePerPage()
    {
        var codecs = new FakeCodecRegistry(FakeCodecRegistry.Format(WellKnownFormatIds.WebP, ".webp", alpha: true, multiFrame: true, quality: true));
        var service = new ExportService(codecs, new FakePdfEngine(), new FakePdfEditor());
        var target = Path.Combine(_folder, "report.webp");

        Assert.True((await service.ExportAsync(new ExportJobSpec(TestDocs.Pdf(3), WellKnownFormatIds.WebP, target), null, default)).Succeeded);

        Assert.Equal(["report-1.webp", "report-2.webp", "report-3.webp"], Directory.GetFiles(_folder, "*.webp").Select(Path.GetFileName).Order());
    }

    private static ImageFrameBuffer Square(int left)
    {
        var frame = ImageFrameBuffer.Create(24, 8, PixelFormatKind.Bgra8Premultiplied);
        frame.FrameDelay = TimeSpan.FromMilliseconds(120);
        for (var y = 0; y < 8; y++)
        {
            for (var x = left; x < left + 8; x++)
            {
                ((ReadOnlySpan<byte>)[0, 0, 255, 255]).CopyTo(frame.GetPixel(x, y));
            }
        }

        return frame;
    }

    private async Task<string> WriteAsync(string name, string formatId, int plays, params ImageFrameBuffer[] frames)
    {
        var path = Path.Combine(_folder, name);
        await using var stream = File.Create(path);
        await _codecs.EncodeAsync(frames, stream, new ImageEncodeOptions(formatId, Quality: 1.0) { LoopCount = plays }, default);
        return path;
    }

    private async Task<DecodedImage> DecodeAsync(string path)
    {
        await using var stream = File.OpenRead(path);
        return await _codecs.DecodeAsync(stream, null, default);
    }
}
