using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Graphics.Imaging;
using Microsoft.Windows.AI;
using Microsoft.Windows.AI.ContentSafety;
using Microsoft.Windows.AI.Imaging;
using Microsoft.Windows.AI.Text;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Vision.Imaging;
using Windows.Graphics;
using CoreOcrLine = PreviewClone.Core.Abstractions.Vision.OcrLine;
using CoreOcrResult = PreviewClone.Core.Abstractions.Vision.OcrResult;
using CoreOcrWord = PreviewClone.Core.Abstractions.Vision.OcrWord;

namespace PreviewClone.Vision.WindowsAi;

/// <summary>
/// The real Tier 1 calls over the WinAppSDK 2.7 Windows AI APIs. Every method is <see cref="MethodImplOptions.NoInlining"/> so
/// that, in a process without the Windows App SDK runtime (tests, or an App build without it), the missing projection assembly
/// surfaces as a catchable <see cref="FileNotFoundException"/>/<see cref="TypeLoadException"/> inside
/// <see cref="WindowsAiBackend"/> instead of failing the caller's JIT.
/// </summary>
internal sealed class WindowsAiPlatform : IWindowsAiPlatform
{
    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.NoInlining)]
    public WindowsAiReadyState GetReadyState(WindowsAiFeature feature) => Map(feature switch
    {
        WindowsAiFeature.TextRecognizer => TextRecognizer.GetReadyState(),
        WindowsAiFeature.ImageObjectExtractor => ImageObjectExtractor.GetReadyState(),
        WindowsAiFeature.ImageDescriptionGenerator => ImageDescriptionGenerator.GetReadyState(),
        WindowsAiFeature.LanguageModel => LanguageModel.GetReadyState(),
        _ => throw new ArgumentOutOfRangeException(nameof(feature)),
    });

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.NoInlining)]
    public async Task<string?> EnsureReadyAsync(WindowsAiFeature feature, IProgress<double>? progress, CancellationToken ct)
    {
        var operation = feature switch
        {
            WindowsAiFeature.TextRecognizer => TextRecognizer.EnsureReadyAsync(),
            WindowsAiFeature.ImageObjectExtractor => ImageObjectExtractor.EnsureReadyAsync(),
            WindowsAiFeature.ImageDescriptionGenerator => ImageDescriptionGenerator.EnsureReadyAsync(),
            WindowsAiFeature.LanguageModel => LanguageModel.EnsureReadyAsync(),
            _ => throw new ArgumentOutOfRangeException(nameof(feature)),
        };
        if (progress is not null)
        {
            operation.Progress = (_, value) => progress.Report(Math.Clamp(value, 0, 1));
        }

        var result = await operation.AsTask(ct).ConfigureAwait(false);
        return result.Status == AIFeatureReadyResultState.Success
            ? null
            : result.ErrorDisplayText is { Length: > 0 } text ? text : result.ExtendedError?.Message ?? "The Windows AI feature could not be prepared.";
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.NoInlining)]
    public async Task<CoreOcrResult> RecognizeTextAsync(ImageFrameBuffer image, CancellationToken ct)
    {
        using var recognizer = await TextRecognizer.CreateAsync().AsTask(ct).ConfigureAwait(false);
        var buffer = ToImageBuffer(image);
        var recognized = await recognizer.RecognizeTextFromImageAsync(buffer).AsTask(ct).ConfigureAwait(false);
        var lines = new List<CoreOcrLine>();
        foreach (var line in recognized.Lines)
        {
            var words = line.Words
                .Where(w => !string.IsNullOrEmpty(w.Text))
                .Select(w => new CoreOcrWord(w.Text, ToQuad(w.BoundingBox), Math.Clamp(w.MatchConfidence, 0, 1)))
                .ToArray();
            if (words.Length > 0)
            {
                lines.Add(new CoreOcrLine(line.Text ?? string.Join(' ', words.Select(w => w.Text)), words, ToQuad(line.BoundingBox), recognized.TextAngle));
            }
        }

        return new CoreOcrResult(lines, null, VisionTier.NpuNative);
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.NoInlining)]
    public async Task<AlphaMask> ExtractObjectAsync(ImageFrameBuffer image, IReadOnlyList<PixelRect> includeRects, IReadOnlyList<(int X, int Y)> includePoints, CancellationToken ct)
    {
        var extractor = await ImageObjectExtractor.CreateWithImageBufferAsync(ToImageBuffer(image)).AsTask(ct).ConfigureAwait(false);
        try
        {
            var hint = new ImageObjectExtractorHint(
                includeRects.Select(r => new RectInt32(r.X, r.Y, r.Width, r.Height)).ToList(),
                includePoints.Select(p => new PointInt32(p.X, p.Y)).ToList(),
                new List<PointInt32>());
            ct.ThrowIfCancellationRequested();
            var mask = extractor.GetImageBufferObjectMask(hint);
            var bytes = new byte[mask.RowStride * mask.PixelHeight];
            mask.CopyToByteArray(bytes);
            var w = mask.PixelWidth;
            var h = mask.PixelHeight;
            var bpp = mask.PixelFormat == ImageBufferPixelFormat.Gray8 ? 1 : 4;
            var alpha = new byte[w * h];
            for (var y = 0; y < h; y++)
            {
                for (var x = 0; x < w; x++)
                {
                    var o = (y * mask.RowStride) + (x * bpp);
                    alpha[(y * w) + x] = bpp == 1 ? bytes[o] : bytes[o + 1];
                }
            }

            if (w != image.Width || h != image.Height)
            {
                alpha = ImageResampler.ResizeBilinear(alpha, w, h, 1, image.Width, image.Height);
            }

            return new AlphaMask(image.Width, image.Height, alpha, VisionTier.NpuNative);
        }
        finally
        {
            (extractor as IDisposable)?.Dispose();
        }
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.NoInlining)]
    public async Task<string> DescribeImageAsync(ImageFrameBuffer image, CancellationToken ct)
    {
        using var generator = await ImageDescriptionGenerator.CreateAsync().AsTask(ct).ConfigureAwait(false);
        var result = await generator.DescribeAsync(ToImageBuffer(image), ImageDescriptionKind.AccessibleDescription, new ContentFilterOptions()).AsTask(ct).ConfigureAwait(false);
        return result.Status == ImageDescriptionResultStatus.Complete
            ? result.Description
            : throw new InvalidOperationException($"The image description was not produced ({result.Status}).");
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.NoInlining)]
    public async Task<string> SummarizeAsync(string text, CancellationToken ct)
    {
        using var model = await LanguageModel.CreateAsync().AsTask(ct).ConfigureAwait(false);
        var summarizer = new TextSummarizer(model);
        var result = await summarizer.SummarizeAsync(text).AsTask(ct).ConfigureAwait(false);
        return result.Status == LanguageModelResponseStatus.Complete
            ? result.Text
            : throw new InvalidOperationException($"The summary was not produced ({result.Status}).");
    }

    private static ImageBuffer ToImageBuffer(ImageFrameBuffer image)
    {
        var bgra = PixelConverter.ToBgra32(image, premultiplied: false);
        return ImageBuffer.CreateForBuffer(bgra.AsBuffer(), ImageBufferPixelFormat.Bgra8, image.Width, image.Height, image.Width * 4);
    }

    private static QuadD ToQuad(RecognizedTextBoundingBox box) => new(
        new PointD(box.TopLeft.X, box.TopLeft.Y),
        new PointD(box.TopRight.X, box.TopRight.Y),
        new PointD(box.BottomRight.X, box.BottomRight.Y),
        new PointD(box.BottomLeft.X, box.BottomLeft.Y));

    private static WindowsAiReadyState Map(AIFeatureReadyState state) => state switch
    {
        AIFeatureReadyState.Ready => WindowsAiReadyState.Ready,
        AIFeatureReadyState.NotReady => WindowsAiReadyState.NotReady,
        AIFeatureReadyState.DisabledByUser => WindowsAiReadyState.DisabledByUser,
        AIFeatureReadyState.CapabilityMissing => WindowsAiReadyState.CapabilityMissing,
        AIFeatureReadyState.NotCompatibleWithSystemHardware => WindowsAiReadyState.NotCompatibleWithSystemHardware,
        AIFeatureReadyState.OSUpdateNeeded => WindowsAiReadyState.OSUpdateNeeded,
        _ => WindowsAiReadyState.NotSupportedOnCurrentSystem,
    };
}
