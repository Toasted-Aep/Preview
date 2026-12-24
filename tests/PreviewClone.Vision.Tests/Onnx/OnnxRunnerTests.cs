using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Geometry;
using PreviewClone.Vision.Onnx;
using PreviewClone.Vision.Tests.TestSupport;

namespace PreviewClone.Vision.Tests.Onnx;

public sealed class OnnxRunnerTests
{
    private static readonly ModelInputSpec Spec64 = ModelInputSpec.ImageNet(64, 64);

    [Fact]
    public void Preprocessor_NormalisesPerChannelInNchwAndBgrOrder()
    {
        var rgb = new byte[] { 255, 128, 0 };
        var spec = new ModelInputSpec(1, 1, [0.5f, 0.5f, 0.5f], [0.5f, 0.25f, 0.5f]);
        var (nchw, _) = TensorPreprocessor.Prepare(rgb, 1, 1, spec);
        Assert.Equal(1f, nchw[0], 3);
        Assert.Equal(((128 / 255f) - 0.5f) / 0.25f, nchw[1], 3);
        Assert.Equal(-1f, nchw[2], 3);

        var (bgr, _) = TensorPreprocessor.Prepare(rgb, 1, 1, spec with { Order = ChannelOrder.Bgr, Layout = TensorLayout.Nhwc });
        Assert.Equal(-1f, bgr[0], 3);
        Assert.Equal(1f, bgr[2], 3);
        Assert.Equal([1L, 1, 1, 3], TensorPreprocessor.Shape(spec with { Layout = TensorLayout.Nhwc }));
    }

    [Fact]
    public void Preprocessor_LetterboxesTopLeftAndPadsWithZero()
    {
        var rgb = Enumerable.Repeat((byte)255, 40 * 20 * 3).ToArray();
        var (tensor, placement) = TensorPreprocessor.Prepare(rgb, 40, 20, Spec64 with { Letterbox = true });
        Assert.Equal(64, placement.ContentWidth);
        Assert.Equal(32, placement.ContentHeight);
        Assert.True(placement.IsLetterboxed);
        Assert.True(tensor[(10 * 64) + 10] > 2f);   // white content, channel R
        Assert.Equal(0f, tensor[(50 * 64) + 10]);   // padding row
    }

    [Fact]
    public void Postprocessor_AppliesSigmoidToLogitsAndCropsLetterboxPadding()
    {
        var probs = MaskPostprocessor.ToProbabilities([-50f, 0f, 50f]);
        Assert.Equal([0f, 0.5f, 1f], probs.Select(p => MathF.Round(p, 3)));
        Assert.Equal([0.2f, 0.9f], MaskPostprocessor.ToProbabilities([0.2f, 0.9f]));

        // 4×4 output covering a letterboxed 4×2 content area (top half) of a 40×20 source; bottom half is padding.
        var plane = new float[] { 1, 1, 0, 0, 1, 1, 0, 0, 1, 1, 1, 1, 1, 1, 1, 1 };
        var placement = InputPlacement.For(40, 20, new ModelInputSpec(4, 4, [0, 0, 0], [1, 1, 1], Letterbox: true));
        var mask = MaskPostprocessor.ToSourceMask(plane, 4, 4, placement, null, VisionTier.CpuFallback);
        Assert.Equal((40, 20), (mask.Width, mask.Height));
        Assert.True(mask[2, 10] > 200);
        Assert.True(mask[37, 10] < 50);
    }

    [Fact]
    public void AdapterSelection_PrefersLuidThenDescriptionThenFirstHardware()
    {
        DxgiAdapter[] adapters =
        [
            new(0, "Microsoft Basic Render Driver", 1, true, 0),
            new(1, "Integrated GPU", 2, false, 128),
            new(2, "Discrete GPU", 3, false, 8192),
        ];
        Assert.Equal(2, DxgiAdapterLocator.SelectIndex(adapters, 3, "Integrated GPU"));
        Assert.Equal(1, DxgiAdapterLocator.SelectIndex(adapters, 99, "integrated gpu"));
        Assert.Equal(1, DxgiAdapterLocator.SelectIndex(adapters, null, "Microsoft Basic Render Driver"));
        Assert.Null(DxgiAdapterLocator.SelectIndex([adapters[0]], null, null));
        Assert.All(DxgiAdapterLocator.Enumerate(), a => Assert.False(string.IsNullOrEmpty(a.Description)));
    }

    [Fact]
    public async Task CpuProvider_RunsHandBuiltCutoutModelAndMapsMaskBackToSource()
    {
        RequireRuntime();
        using var runner = new OnnxRunner(new VisionOptions { EnableDirectML = false });
        var session = runner.GetSession("cutout64", OnnxModelBuilder.MeanSigmoidMask(64, 64));
        Assert.Equal(OnnxExecutionProvider.Cpu, session.Provider);
        Assert.Same(session, runner.GetSession("cutout64", []));

        var (image, truth) = BrightSubject(160, 100);
        var mask = await OnnxSegmenter.ExtractForegroundAsync(session, Spec64 with { Letterbox = true }, image, refine: true, TestContext.Current.CancellationToken);

        Assert.Equal(VisionTier.CpuFallback, mask.Tier);
        Assert.True(mask.IntersectionOverUnion(truth) >= 0.9, $"IoU {mask.IntersectionOverUnion(truth):F3}");
    }

    [Fact]
    public async Task Unload_DuringARun_RetiresTheSession_AndReleasesItOnlyWhenTheRunReturns()
    {
        RequireRuntime();
        var runner = new OnnxRunner(new VisionOptions { EnableDirectML = false });
        var model = Path.Combine(Path.GetTempPath(), "pc-onnx-" + Guid.NewGuid().ToString("N") + ".onnx");
        await File.WriteAllBytesAsync(model, OnnxModelBuilder.MeanSigmoidMask(64, 64), TestContext.Current.CancellationToken);
        try
        {
            var session = runner.GetSession(model);
            var input = new Dictionary<string, OnnxTensor> { [session.InputNames[0]] = new(new float[3 * 64 * 64], [1, 3, 64, 64]) };
            Assert.True(session.TryAcquire()); // a run in flight on another thread

            runner.Unload(model);              // Settings > Delete while Remove Background runs
            runner.Dispose();                  // and app exit

            Assert.False(session.IsReleased);
            Assert.Single(session.Run(input, TestContext.Current.CancellationToken)); // the native session is still alive
            await Assert.ThrowsAsync<ObjectDisposedException>(() => session.RunAsync(input, TestContext.Current.CancellationToken));
            session.ReleaseLease();
            Assert.True(session.IsReleased);
        }
        finally
        {
            File.Delete(model);
        }
    }

    [Fact]
    public async Task DirectMLProvider_RunsHandBuiltModelOnTheDefaultAdapter()
    {
        RequireRuntime();
        using var runner = new OnnxRunner(new VisionOptions { EnableDirectML = true });
        if (!runner.PrefersDirectML)
        {
            Assert.Skip($"DirectML EP unavailable here (providers: {string.Join(", ", OnnxRunner.AvailableProviders)}; adapter index: {runner.DirectMLDeviceId?.ToString() ?? "none"}).");
        }

        var session = runner.GetSession("cutout64-dml", OnnxModelBuilder.MeanSigmoidMask(64, 64));
        if (session.Provider != OnnxExecutionProvider.DirectML)
        {
            Assert.Skip("The DirectML execution provider could not initialise on this machine; the runner fell back to the CPU EP.");
        }

        var (image, truth) = BrightSubject(64, 64);
        var mask = await OnnxSegmenter.ExtractForegroundAsync(session, Spec64, image, refine: false, TestContext.Current.CancellationToken);
        Assert.Equal(VisionTier.DirectMlFallback, mask.Tier);
        Assert.True(mask.IntersectionOverUnion(truth) >= 0.9);
    }

    [Fact]
    public async Task SamPath_FeedsStandardDecoderInputsAndUsesBoxPrompt()
    {
        RequireRuntime();
        using var runner = new OnnxRunner(new VisionOptions { EnableDirectML = false });
        var encoder = runner.GetSession("enc", new OnnxModelBuilder()
            .Input("image", 1, 3, 64, 64)
            .Node("Identity", ["image"], ["image_embeddings"])
            .Output("image_embeddings", 1, 3, 64, 64)
            .Build());
        var decoder = runner.GetSession("dec", new OnnxModelBuilder()
            .Input("image_embeddings", 1, 3, 64, 64)
            .Input("point_coords", 1, -1, 2)
            .Input("point_labels", 1, -1)
            .Input("mask_input", 1, 1, 256, 256)
            .Input("has_mask_input", 1)
            .Input("orig_im_size", 2)
            .Scalar("gain", 10f)
            .Node("ReduceMean", ["image_embeddings"], ["mean"], axes: [1], keepDims: 1)
            .Node("Mul", ["mean", "gain"], ["masks"])
            .Node("ReduceMean", ["point_coords"], ["iou_predictions"], axes: [1, 2], keepDims: 0)
            .Output("masks", 1, 1, 64, 64)
            .Output("iou_predictions", 1)
            .Build());

        var placement = InputPlacement.For(128, 64, Spec64 with { Letterbox = true });
        var inputs = OnnxSegmenter.BuildDecoderInputs(decoder, new OnnxTensor(new float[3 * 64 * 64], [1, 3, 64, 64]), placement, new ObjectPrompt([new PointD(10, 20)], new RectD(0, 0, 64, 32)));
        Assert.Equal([5f, 10f, 0f, 0f, 32f, 16f], inputs["point_coords"].Data);
        Assert.Equal([1f, 2f, 3f], inputs["point_labels"].Data);
        Assert.Equal([64f, 128f], inputs["orig_im_size"].Data);

        var (image, truth) = BrightSubject(128, 64);
        var mask = await OnnxSegmenter.ExtractObjectAsync(encoder, Spec64 with { Letterbox = true }, decoder, image, ObjectPrompt.FromPoint(new PointD(64, 32)), refine: true, TestContext.Current.CancellationToken);
        Assert.True(mask.IntersectionOverUnion(truth) >= 0.9, $"IoU {mask.IntersectionOverUnion(truth):F3}");
    }

    [Fact]
    public void SamEncoderWithBuiltInPreprocessing_GetsUnpaddedRawHwcPixels()
    {
        RequireRuntime();
        using var runner = new OnnxRunner(new VisionOptions { EnableDirectML = false });
        var encoder = runner.GetSession("hwc", new OnnxModelBuilder()
            .Input("input_image", -1, -2, 3)
            .Node("Identity", ["input_image"], ["image_embeddings"])
            .Output("image_embeddings", -1, -2, 3)
            .Build());
        var rgb = Enumerable.Repeat((byte)200, 200 * 100 * 3).ToArray();

        var (input, placement) = OnnxSegmenter.PrepareEncoderInput(encoder, ModelInputSpec.ImageNet(1024, 1024), rgb, 200, 100);

        Assert.Equal([512L, 1024, 3], input.Shape);
        Assert.Equal((1024, 512), (placement.ContentWidth, placement.ContentHeight));
        Assert.All(input.Data.Take(30), v => Assert.Equal(200f, v));
    }

    internal static (Core.Documents.ImageFrameBuffer Image, AlphaMask Truth) BrightSubject(int w, int h)
    {
        bool Inside(int x, int y) => x >= w / 4 && x < w * 3 / 4 && y >= h / 4 && y < h * 3 / 4;
        var image = TestImages.Create(w, h, (x, y) => Inside(x, y) ? ((byte)240, (byte)230, (byte)220) : ((byte)20, (byte)30, (byte)40));
        return (image, TestImages.Mask(w, h, Inside));
    }

    private static void RequireRuntime()
    {
        if (!OnnxRunner.IsRuntimeAvailable)
        {
            Assert.Skip("The native ONNX Runtime could not be loaded: " + OnnxRunner.RuntimeError);
        }
    }
}
