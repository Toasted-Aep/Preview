using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using PreviewClone.Core.Abstractions.Preferences;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Vision.Models;
using PreviewClone.Vision.Ocr;
using PreviewClone.Vision.Onnx;
using PreviewClone.Vision.Tests.Onnx;
using PreviewClone.Vision.Tests.TestSupport;
using PreviewClone.Vision.TextLayers;
using PreviewClone.Vision.WindowsAi;

namespace PreviewClone.Vision.Tests.Service;

public sealed class VisionServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "PreviewCloneVisionTests", Guid.NewGuid().ToString("N"));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task TextRecognition_PrefersTier1AndFallsBackToWindowsOcrWhenItFails()
    {
        var platform = new FakeWindowsAiPlatform();
        platform.ReadyAll();
        var ocr = new FakeOcr("en-GB");
        using var service = Create(platform, ocr);

        Assert.Equal(VisionTier.NpuNative, (await service.GetReadinessAsync(VisionCapability.TextRecognition, Ct)).Tier);
        Assert.Equal(VisionTier.NpuNative, (await service.RecognizeTextAsync(TestImages.Page(40, 20), OcrOptions.Default, Ct)).Tier);

        platform.RunFailure = new InvalidOperationException("NPU busy");
        var result = await service.RecognizeTextAsync(TestImages.Page(40, 20), new OcrOptions("en-US", 0.5), Ct);
        Assert.Equal(VisionTier.CpuFallback, result.Tier);
        Assert.Equal("en-GB", ocr.LastLanguage);
        Assert.Equal("ocr", result.Text);
        Assert.Equal(VisionTier.CpuFallback, (await service.GetReadinessAsync(VisionCapability.TextRecognition, Ct)).Tier);
    }

    [Fact]
    public async Task NoTier1AndNoOcrLanguage_ReportsReasonsAndThrowsInvalidOperation()
    {
        using var service = Create(new FakeWindowsAiPlatform(), new FakeOcr());
        var text = await service.GetReadinessAsync(VisionCapability.TextRecognition, Ct);
        Assert.Equal((VisionTier.Unavailable, false, VisionService.NoOcrReason), (text.Tier, text.IsReady, text.Reason));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RecognizeTextAsync(TestImages.Page(8, 8), OcrOptions.Default, Ct));

        var describe = await service.GetReadinessAsync(VisionCapability.ImageDescription, Ct);
        Assert.Equal((VisionTier.Unavailable, WindowsAiBackend.NoCopilotPcReason), (describe.Tier, describe.Reason));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SummarizeAsync("Some text.", Ct));

        var form = await service.GetReadinessAsync(VisionCapability.FormLayoutDetection, Ct);
        Assert.Equal((VisionTier.CpuFallback, true), (form.Tier, form.IsReady));
    }

    [Fact]
    public async Task Tier1Ready_DescriptionAndSummaryRunOnTheNpu()
    {
        var platform = new FakeWindowsAiPlatform();
        platform.ReadyAll();
        using var service = Create(platform, new FakeOcr());
        Assert.Equal("A test image.", await service.DescribeImageAsync(TestImages.Page(8, 8), Ct));
        Assert.Equal("Summary.", await service.SummarizeAsync("Long text.", Ct));
        var mask = await service.ExtractForegroundAsync(TestImages.Page(30, 20), ForegroundOptions.Default, Ct);
        Assert.Equal(VisionTier.NpuNative, mask.Tier);
        Assert.Equal([new PixelRect(0, 0, 30, 20)], platform.LastRects);
    }

    [Fact]
    public async Task Foreground_WithoutModel_UsesCpuFallbackAndAdvertisesTheDownload()
    {
        var model = OnnxModelBuilder.MeanSigmoidMask(64, 64);
        using var manager = Manager(new Uri("https://example.invalid/cutout.onnx"), model, AiDownloadConsent.Unknown);
        using var service = Create(new FakeWindowsAiPlatform(), new FakeOcr(), manager);

        var readiness = await service.GetReadinessAsync(VisionCapability.ForegroundExtraction, Ct);
        Assert.Equal((VisionTier.CpuFallback, true, VisionService.LowerQualityReason), (readiness.Tier, readiness.IsReady, readiness.Reason));
        if (OnnxRunner.IsRuntimeAvailable)
        {
            Assert.True(readiness.RequiresDownload);
            Assert.Equal(model.Length, readiness.DownloadSizeBytes);
            Assert.Equal(("cutout", "MIT"), (readiness.ModelId, readiness.Licence));
        }

        // Without consent EnsureReady never downloads.
        Assert.Equal(readiness, await service.EnsureReadyAsync(VisionCapability.ForegroundExtraction, null, Ct));

        var (image, truth) = OnnxRunnerTests.BrightSubject(160, 120);
        var mask = await service.ExtractForegroundAsync(image, ForegroundOptions.Default, Ct);
        Assert.Equal(VisionTier.CpuFallback, mask.Tier);
        Assert.True(mask.IntersectionOverUnion(truth) >= 0.9);
    }

    [Fact]
    public async Task EnsureReady_WithConsentDownloadsTheModelAndRoutesToOnnx()
    {
        if (!OnnxRunner.IsRuntimeAvailable)
        {
            Assert.Skip("The native ONNX Runtime could not be loaded: " + OnnxRunner.RuntimeError);
        }

        var model = OnnxModelBuilder.MeanSigmoidMask(64, 64);
        using var server = new LocalModelServer(model);
        using var manager = Manager(server.ModelUri, model, AiDownloadConsent.Granted);
        using var service = Create(new FakeWindowsAiPlatform(), new FakeOcr(), manager);
        var changed = new List<VisionCapability?>();
        service.ReadinessChanged += (_, e) => changed.Add(e.Capability);
        var progress = new List<double>();

        var readiness = await service.EnsureReadyAsync(VisionCapability.ForegroundExtraction, new SyncProgress(progress.Add), Ct);

        Assert.True(readiness.IsReady);
        Assert.Null(readiness.Reason);
        Assert.False(readiness.RequiresDownload);
        Assert.Contains(readiness.Tier, new[] { VisionTier.DirectMlFallback, VisionTier.CpuFallback });
        Assert.Contains(VisionCapability.ForegroundExtraction, changed);
        Assert.NotEmpty(progress);
        var (image, truth) = OnnxRunnerTests.BrightSubject(128, 96);
        var mask = await service.ExtractForegroundAsync(image, ForegroundOptions.Default, Ct);
        Assert.Equal(readiness.Tier, mask.Tier);
        Assert.True(mask.IntersectionOverUnion(truth) >= 0.9);
    }

    [Fact]
    public async Task EnsureReady_OfflineNeverThrowsAndKeepsTheCpuFallback()
    {
        var model = OnnxModelBuilder.MeanSigmoidMask(64, 64);
        using var manager = Manager(new Uri($"http://127.0.0.1:{LocalModelServer.FreePort()}/cutout.onnx"), model, AiDownloadConsent.Granted);
        using var service = Create(new FakeWindowsAiPlatform(), new FakeOcr(), manager);

        var readiness = await service.EnsureReadyAsync(VisionCapability.ForegroundExtraction, null, Ct);
        Assert.True(readiness.IsReady);
        Assert.Equal(VisionTier.CpuFallback, readiness.Tier);
        if (OnnxRunner.IsRuntimeAvailable)
        {
            Assert.StartsWith("Download failed", readiness.Reason, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ObjectExtraction_WithoutModels_SeedsClassicalSegmentationWithThePrompt()
    {
        using var service = Create(new FakeWindowsAiPlatform(), new FakeOcr());
        bool Left(int x, int y) => x is >= 20 and < 60 && y is >= 30 and < 90;
        bool Right(int x, int y) => x is >= 100 and < 140 && y is >= 30 and < 90;
        var image = TestImages.Create(160, 120, (x, y) => Left(x, y) ? ((byte)220, (byte)40, (byte)40) : Right(x, y) ? ((byte)40, (byte)40, (byte)220) : ((byte)235, (byte)235, (byte)225));

        var mask = await service.ExtractObjectAsync(image, new ObjectPrompt([new PointD(40, 60)], new RectD(10, 20, 60, 80)), Ct);

        Assert.Equal(VisionTier.CpuFallback, mask.Tier);
        Assert.True(mask.IntersectionOverUnion(TestImages.Mask(160, 120, Left)) >= 0.85, $"IoU {mask.IntersectionOverUnion(TestImages.Mask(160, 120, Left)):F3}");
        Assert.True(mask[120, 60] < 128);
    }

    [Fact]
    public async Task PreferredOcrLanguageChange_InvalidatesTheCacheAndRaisesReadinessChanged()
    {
        var store = new FakePreferencesStore();
        var ocr = new FakeOcr("en-GB", "it-IT");
        using var service = new VisionService(new VisionOptions { ModelsDirectory = _root }, new WindowsAiBackend(new FakeWindowsAiPlatform(), () => true, () => true), ocr, null, null, store, null);
        var raised = new List<VisionCapability?>();
        service.ReadinessChanged += (_, e) => raised.Add(e.Capability);
        await service.GetReadinessAsync(VisionCapability.TextRecognition, Ct);

        await store.SaveAsync(store.Current with { PreferredOcrLanguage = "it" });
        await service.RecognizeTextAsync(TestImages.Page(8, 8), OcrOptions.Default, Ct);

        Assert.Equal([VisionCapability.TextRecognition], raised);
        Assert.Equal("it-IT", ocr.LastLanguage);
    }

    [Fact]
    public async Task AddPreviewCloneVision_ReplacesNullServiceAndRegistersModelManagerAndTextLayers()
    {
        var services = new ServiceCollection().AddSingleton<IVisionService>(NullVisionService.Instance);
        services.AddSingleton(new VisionOptions { ModelsDirectory = _root, EnableWindowsAi = false });
        await using var provider = services.AddPreviewCloneVision().AddPreviewCloneVision().BuildServiceProvider(validateScopes: true);

        var vision = Assert.IsType<VisionService>(Assert.Single(provider.GetServices<IVisionService>()));
        Assert.Same(provider.GetRequiredService<ModelManager>(), provider.GetRequiredService<IModelManager>());
        Assert.IsType<TextLayerProvider>(provider.GetRequiredService<ITextLayerProvider>());
        var describe = await vision.GetReadinessAsync(VisionCapability.ImageDescription, Ct);
        Assert.Equal(WindowsAiBackend.DisabledByOptionsReason, describe.Reason);
    }

    private VisionService Create(FakeWindowsAiPlatform platform, FakeOcr ocr, ModelManager? models = null)
    {
        var options = new VisionOptions { ModelsDirectory = _root, EnableDirectML = false };
        return new VisionService(options, new WindowsAiBackend(platform, () => true, () => true), ocr, models, new OnnxRunner(options), null, null);
    }

    private ModelManager Manager(Uri uri, byte[] content, AiDownloadConsent consent)
    {
        var json = $$"""
            { "models": [
              { "id": "cutout", "name": "Test cutout", "capability": "ForegroundExtraction", "role": "Cutout", "licence": "MIT",
                "uri": "{{uri}}", "sizeBytes": {{content.Length}}, "sha256": "{{Convert.ToHexStringLower(SHA256.HashData(content))}}",
                "input": { "width": 64, "height": 64, "mean": [0.485, 0.456, 0.406], "std": [0.229, 0.224, 0.225], "letterbox": true } } ] }
            """;
        var store = new FakePreferencesStore(PreviewPreferences.Default with { AiDownloadConsent = consent });
        return new ModelManager(ModelCatalog.Parse(json), new VisionOptions { ModelsDirectory = _root }, store);
    }

    private sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }

    internal sealed class FakeOcr(params string[] languages) : IOcrBackend
    {
        public IReadOnlyList<string> AvailableLanguages { get; } = languages;

        public string? LastLanguage { get; private set; }

        public Task<OcrResult> RecognizeAsync(ImageFrameBuffer image, string? languageTag, CancellationToken ct)
        {
            LastLanguage = languageTag;
            var words = new[]
            {
                new OcrWord("ocr", QuadD.FromRect(new RectD(2, 2, 20, 8)), 0.9),
                new OcrWord("low", QuadD.FromRect(new RectD(30, 2, 20, 8)), 0.2),
            };
            return Task.FromResult(new OcrResult([OcrLine.FromWords(words)], languageTag, VisionTier.CpuFallback));
        }
    }
}
