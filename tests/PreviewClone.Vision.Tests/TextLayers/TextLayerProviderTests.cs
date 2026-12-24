using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Abstractions.Preferences;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Color;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Vision.Ocr;
using PreviewClone.Vision.Tests.TestSupport;
using PreviewClone.Vision.TextLayers;
using PreviewClone.Vision.WindowsAi;

namespace PreviewClone.Vision.Tests.TextLayers;

public sealed class TextLayerProviderTests
{
    private static readonly PdfPageGeometry Page = PdfPageGeometry.FromSize(new SizeD(300, 200));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task NativeTextPage_BuildsWordQuadsInPagePointsWithoutOcr()
    {
        var vision = new FakeVision();
        var (doc, _) = PdfDocument("Hello native world here\r\nSecond line of text");
        var layer = await new TextLayerProvider(vision).GetTextLayerAsync(doc, 0, Ct);

        Assert.Equal((TextLayerSource.Native, CoordinateSpaceKind.PdfPagePoints, 2), (layer.Source, layer.Space, layer.Lines.Count));
        Assert.Equal("Hello native world here\nSecond line of text", layer.Text);
        var native = layer.Lines[0].Words[1];
        Assert.Equal("native", native.Text);
        Assert.Equal(new PointD(80, 180), native.Quad.TopLeft);      // visual top-left in y-up user space
        Assert.Equal(new PointD(140, 168), native.Quad.BottomRight);
        Assert.Equal(((PdfDocState)doc.Payload).PageOrder[0].Id, layer.PageId);
        Assert.Equal(0, vision.Calls);
    }

    [Fact]
    public async Task ScannedPage_IsRecognisedOnceCachedPerRevisionAndRaisesUpdated()
    {
        var vision = new FakeVision();
        var (doc, handle) = PdfDocument(string.Empty, FakePdfHandle.FullPageImage(Page));
        var provider = new TextLayerProvider(vision);
        var updates = 0;
        provider.TextLayerUpdated += (_, e) => updates += e.Document == doc ? 1 : 0;

        var layer = await provider.GetTextLayerAsync(doc, 0, Ct);
        Assert.Equal((TextLayerSource.Ocr, VisionTier.CpuFallback, "en-GB"), (layer.Source, layer.Tier, layer.LanguageTag));
        Assert.Equal("scanned", layer.Text);
        var quad = layer.Lines[0].Words[0].Quad;               // 100,50 px at 300 DPI → 24,188 pt (y-up)
        Assert.InRange(quad.TopLeft.X, 23.95, 24.05);
        Assert.InRange(quad.TopLeft.Y, 187.95, 188.05);
        Assert.Same(layer, await provider.GetTextLayerAsync(doc, 0, Ct));
        Assert.Same(layer, provider.TryGetCached(doc, 0));
        Assert.Equal((1, 1, 1), (vision.Calls, handle.RenderCount, updates));

        handle.Revision++;
        Assert.Null(provider.TryGetCached(doc, 0));
        Assert.Equal(1, (await provider.GetTextLayerAsync(doc, 0, Ct)).Revision);
        provider.Invalidate(doc);
        await provider.GetTextLayerAsync(doc, 0, Ct);
        Assert.Equal(3, vision.Calls);
    }

    [Fact]
    public async Task FewNativeCharactersOnAScan_MergesOcrAroundNativeWords()
    {
        var vision = new FakeVision { ExtraWordAt = new RectD(83, 83, 125, 50) };   // overlaps native "p.1" (20..50 pt, 20..32 pt from the top)
        var (doc, _) = PdfDocument("p.1", FakePdfHandle.FullPageImage(Page));
        var layer = await new TextLayerProvider(vision).GetTextLayerAsync(doc, 0, Ct);

        Assert.Equal(TextLayerSource.Mixed, layer.Source);
        Assert.Equal(["p.1", "scanned"], layer.Lines.SelectMany(l => l.Words).Select(w => w.Text));
    }

    [Fact]
    public async Task TextlessPageWithoutImages_OrVectorFillsOnly_IsNotRecognised()
    {
        var vision = new FakeVision();
        var (doc, _) = PdfDocument(string.Empty, FakePdfHandle.FullPageImage(Page, ImageContentClass.ChromaticFill));
        var layer = await new TextLayerProvider(vision).GetTextLayerAsync(doc, 0, Ct);
        Assert.True(layer.IsEmpty);
        Assert.Equal(0, vision.Calls);
        Assert.True(TextLayerProvider.IsScannedPage(0, 0.5));
        Assert.False(TextLayerProvider.IsScannedPage(200, 1));
        Assert.Equal(0.25, TextLayerProvider.ImageCoverage([new PdfImageRegion(0, [new(0, 0), new(150, 0), new(150, 100), new(0, 100)], new RectD(0, 0, 150, 100), ImageContentClass.Monochrome)], Page), 6);
    }

    [Fact]
    public async Task ImageFrames_AreRecognisedPerFrameInstanceAndLiveTextCanBeTurnedOff()
    {
        var vision = new FakeVision();
        var state = new ImageDocState([TestImages.Page(400, 300)]);
        var doc = new PreviewDocument(state);
        var store = new FakePreferencesStore();
        var provider = new TextLayerProvider(vision, store);

        var layer = await provider.GetTextLayerAsync(doc, 0, Ct);
        Assert.Equal((CoordinateSpaceKind.ImagePixels, "scanned"), (layer.Space, layer.Text));
        Assert.Equal(new PointD(100, 50), layer.Lines[0].Words[0].Quad.TopLeft);
        await provider.GetTextLayerAsync(doc, 0, Ct);
        state.Frames[0] = TestImages.Page(400, 300);
        Assert.Null(provider.TryGetCached(doc, 0));
        await provider.GetTextLayerAsync(doc, 0, Ct);
        Assert.Equal(2, vision.Calls);

        await store.SaveAsync(store.Current with { LiveTextEnabled = false });
        Assert.True((await provider.GetTextLayerAsync(doc, 0, Ct)).IsEmpty);
    }

    [Fact]
    public async Task ChangingThePreferredOcrLanguage_DropsRecognisedLayers()
    {
        var vision = new FakeVision();
        var doc = new PreviewDocument(new ImageDocState([TestImages.Page(400, 300)]));
        var store = new FakePreferencesStore();
        var provider = new TextLayerProvider(vision, store);
        await provider.GetTextLayerAsync(doc, 0, Ct);

        await store.SaveAsync(store.Current with { LiveTextEnabled = true });
        Assert.NotNull(provider.TryGetCached(doc, 0)); // unrelated preference changes keep the layer
        await store.SaveAsync(store.Current with { PreferredOcrLanguage = "de-DE" });

        Assert.Null(provider.TryGetCached(doc, 0));
        await provider.GetTextLayerAsync(doc, 0, Ct);
        Assert.Equal(2, vision.Calls);
    }

    [Fact]
    public async Task CancellingTheOnlyWaiter_CancelsTheOcrPass()
    {
        var vision = new FakeVision { Block = true };
        var doc = new PreviewDocument(new ImageDocState([TestImages.Page(64, 64)]));
        var provider = new TextLayerProvider(vision);
        using var cts = new CancellationTokenSource();

        var pending = provider.GetTextLayerAsync(doc, 0, cts.Token);
        await vision.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.True(await vision.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.Null(provider.TryGetCached(doc, 0));
    }

    [Fact]
    public async Task Integration_ScannedPdfPageIsRecognisedWithInstalledWindowsOcr()
    {
        var ocr = new WindowsMediaOcrEngine();
        if (ocr.ResolveLanguageFor("en", null) is null)
        {
            Assert.Skip("No Windows OCR language pack is installed on this machine.");
        }

        using var vision = new VisionService(new VisionOptions(), new WindowsAiBackend(null), ocr, null, null, null, null);
        var (doc, handle) = PdfDocument(string.Empty, FakePdfHandle.FullPageImage(Page));
        handle.Render = r =>
        {
            var (w, h) = r.GetPagePixelSize(Page.DisplaySizePoints);
            var fontPx = (int)Math.Round(14 * r.PixelsPerPoint);
            return TextRaster.Render(w, h, [((int)(20 * r.PixelsPerPoint), (int)(30 * r.PixelsPerPoint), "Quarterly report 2026")], fontPx);
        };

        var layer = await new TextLayerProvider(vision).GetTextLayerAsync(doc, 0, Ct);

        Assert.Equal(TextLayerSource.Ocr, layer.Source);
        Assert.Contains("2026", layer.Text, StringComparison.Ordinal);
        var word = layer.Lines.SelectMany(l => l.Words).First(w => w.Text.Contains("2026", StringComparison.Ordinal));
        Assert.InRange(word.Quad.Bounds.Y, 140, 180);   // ~30 pt below the top of a 200 pt page, in y-up points
    }

    private static (PreviewDocument Doc, FakePdfHandle Handle) PdfDocument(string text, params PdfImageRegion[] regions)
    {
        var handle = new FakePdfHandle(Page, text) { Regions = regions };
        var doc = new PreviewDocument(new PdfDocState([new PdfPageRef(Guid.NewGuid(), 0, null, Page, null)])) { EngineHandle = handle };
        return (doc, handle);
    }

    private sealed class FakeVision : IVisionService
    {
        public int Calls { get; private set; }

        public bool Block { get; init; }

        public RectD? ExtraWordAt { get; init; }

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<VisionReadiness> GetReadinessAsync(VisionCapability capability, CancellationToken ct = default)
            => Task.FromResult(new VisionReadiness(capability, VisionTier.CpuFallback, true, null));

        public Task<VisionReadiness> EnsureReadyAsync(VisionCapability capability, IProgress<double>? progress = null, CancellationToken ct = default)
            => GetReadinessAsync(capability, ct);

        public async Task<OcrResult> RecognizeTextAsync(ImageFrameBuffer image, OcrOptions options, CancellationToken ct = default)
        {
            Calls++;
            if (Block)
            {
                Started.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                catch (OperationCanceledException)
                {
                    Cancelled.TrySetResult(true);
                    throw;
                }
            }

            var words = new List<OcrLine> { OcrLine.FromWords([new OcrWord("scanned", QuadD.FromRect(new RectD(100, 50, 200, 40)))]) };
            if (ExtraWordAt is { } extra)
            {
                words.Insert(0, OcrLine.FromWords([new OcrWord("p1", QuadD.FromRect(extra))]));
            }

            return new OcrResult(words, "en-GB", VisionTier.CpuFallback);
        }
    }
}
