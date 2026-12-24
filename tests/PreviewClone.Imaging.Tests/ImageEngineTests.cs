using ImageMagick;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Documents;
using PreviewClone.Imaging.Engine;
using PreviewClone.Imaging.Tests.TestSupport;

namespace PreviewClone.Imaging.Tests;

public sealed class ImageEngineTests
{
    private readonly FakeOverlayFactory _overlays = new();

    private ImageEngine CreateEngine() => new(Fixtures.Registry, _overlays);

    [Fact]
    public async Task OpenAsync_File_BuildsDocumentPayloadMetadataAndCapabilities()
    {
        var path = Path.Combine(Path.GetTempPath(), $"pc-imaging-{Guid.NewGuid():N}.png");
        var bytes = await Fixtures.EncodeAsync(new ImageEncodeOptions(WellKnownFormatIds.Png, DpiX: 144, DpiY: 144), Fixtures.Gradient(20, 10));
        await File.WriteAllBytesAsync(path, bytes, TestContext.Current.CancellationToken);
        try
        {
            await using var document = await CreateEngine().OpenAsync(new FileDocumentSource(path), DocumentOpenOptions.Default, TestContext.Current.CancellationToken);

            Assert.Equal(DocumentKind.Image, document.Kind);
            Assert.Equal(path, document.FilePath);
            Assert.Equal(1, _overlays.CreatedCount);
            Assert.Equal(DocumentKind.Image, _overlays.LastKind);
            var state = document.GetPayload<ImageDocState>();
            Assert.Equal(WellKnownFormatIds.Png, state.SourceFormatId);
            Assert.Equal((20, 10), (state.PixelWidth, state.PixelHeight));
            Assert.InRange(state.DpiX, 143.5, 144.5);
            Assert.False(state.SourceHasAlpha);
            Assert.Equal(20, document.Metadata.PixelWidth);
            Assert.Equal(10, document.Metadata.PixelHeight);
            Assert.Equal(1, document.Metadata.PageCount);
            Assert.Equal(bytes.LongLength, document.Metadata.FileSizeBytes);
            Assert.False(string.IsNullOrEmpty(document.Metadata.ColorSpace));
            Assert.Equal(ImageEngine.BaseCapabilities, document.Capabilities);
            Assert.False(document.HasCapability(DocumentCapabilities.RemoveBackground));
            Assert.False(document.IsDirty);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task OpenAsync_AnimatedGifStream_IsMultiFrame()
    {
        using var images = new MagickImageCollection();
        images.Add(new MagickImage(MagickColors.Red, 6, 6) { AnimationDelay = 5 });
        images.Add(new MagickImage(MagickColors.Blue, 6, 6) { AnimationDelay = 5 });
        var gif = Fixtures.Encode(images, MagickFormat.Gif);

        await using var document = await CreateEngine().OpenAsync(new StreamDocumentSource(new MemoryStream(gif), "loop.gif"), DocumentOpenOptions.Default, TestContext.Current.CancellationToken);

        Assert.Equal("loop.gif", document.DisplayName);
        Assert.Null(document.FilePath);
        Assert.True(document.HasCapability(DocumentCapabilities.MultiFrame));
        Assert.Equal(2, document.GetPayload<ImageDocState>().Frames.Count);
        Assert.Equal(2, document.Metadata.PageCount);
    }

    [Fact]
    public async Task OpenAsync_ClipboardBitmap_CreatesUntitledPngDocument()
    {
        var bitmap = ImageFrameBuffer.CreateFilled(5, 4, 0, 0, 0, 0);

        await using var document = await CreateEngine().OpenAsync(new BitmapDocumentSource(bitmap, ""), new DocumentOpenOptions(PersistenceOverride: PersistenceMode.ReadOnly), TestContext.Current.CancellationToken);

        Assert.Equal(PreviewDocument.UntitledDisplayName, document.DisplayName);
        Assert.True(document.IsReadOnly);
        var state = document.GetPayload<ImageDocState>();
        Assert.Equal(WellKnownFormatIds.Png, state.SourceFormatId);
        Assert.True(state.SourceHasAlpha);
        Assert.NotSame(bitmap, state.Frames[0]);
        Assert.True(bitmap.ContentEquals(state.Frames[0]));
    }

    [Fact]
    public void CanOpen_AcceptsKnownExtensionsAndSniffedContent()
    {
        var engine = CreateEngine();

        Assert.Equal(DocumentKind.Image, engine.Kind);
        Assert.Contains(".jpg", engine.SupportedExtensions);
        Assert.Contains(".exr", engine.SupportedExtensions);
        Assert.Contains(".nef", engine.SupportedExtensions);
        Assert.DoesNotContain(".pdf", engine.SupportedExtensions);
        Assert.True(engine.CanOpen(".png", []));
        Assert.True(engine.CanOpen(".bin", Convert.FromHexString("FFD8FFE000104A464946")));
        Assert.False(engine.CanOpen(".pdf", "%PDF-1.7"u8));
    }

    [Fact]
    public async Task CreateFrameDocument_ExtractsOneFrame()
    {
        var state = new ImageDocState([Fixtures.Gradient(4, 4), ImageFrameBuffer.CreateFilled(4, 4, 1, 2, 3, 255)]) { SourceFormatId = WellKnownFormatIds.Gif };
        await using var source = new PreviewDocument(state, "C:\\images\\anim.gif");

        await using var extracted = CreateEngine().CreateFrameDocument(source, 1);

        var single = Assert.Single(extracted.GetPayload<ImageDocState>().Frames);
        Assert.True(single.ContentEquals(state.Frames[1]));
        Assert.NotSame(state.Frames[1], single);
        Assert.Equal(WellKnownFormatIds.Gif, extracted.GetPayload<ImageDocState>().SourceFormatId);
        Assert.Contains("frame 2", extracted.DisplayName, StringComparison.Ordinal);
        Assert.False(extracted.HasCapability(DocumentCapabilities.MultiFrame));
    }
}
