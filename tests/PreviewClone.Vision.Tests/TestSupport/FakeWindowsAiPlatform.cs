using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Vision.WindowsAi;

namespace PreviewClone.Vision.Tests.TestSupport;

internal sealed class FakeWindowsAiPlatform : IWindowsAiPlatform
{
    public Dictionary<WindowsAiFeature, WindowsAiReadyState> States { get; } = [];

    public Exception? ProbeFailure { get; set; }

    public Exception? RunFailure { get; set; }

    public int ProbeCount { get; private set; }

    public List<string> Calls { get; } = [];

    public IReadOnlyList<PixelRect> LastRects { get; private set; } = [];

    public WindowsAiReadyState GetReadyState(WindowsAiFeature feature)
    {
        ProbeCount++;
        if (ProbeFailure is not null)
        {
            throw ProbeFailure;
        }

        return States.TryGetValue(feature, out var s) ? s : WindowsAiReadyState.NotSupportedOnCurrentSystem;
    }

    public Task<string?> EnsureReadyAsync(WindowsAiFeature feature, IProgress<double>? progress, CancellationToken ct)
    {
        progress?.Report(1);
        States[feature] = WindowsAiReadyState.Ready;
        return Task.FromResult<string?>(null);
    }

    public Task<OcrResult> RecognizeTextAsync(ImageFrameBuffer image, CancellationToken ct)
    {
        Record(nameof(RecognizeTextAsync));
        var word = new OcrWord("npu", QuadD.FromRect(new RectD(1, 1, 10, 5)), 0.9);
        return Task.FromResult(new OcrResult([OcrLine.FromWords([word])], null, VisionTier.NpuNative));
    }

    public Task<AlphaMask> ExtractObjectAsync(ImageFrameBuffer image, IReadOnlyList<PixelRect> includeRects, IReadOnlyList<(int X, int Y)> includePoints, CancellationToken ct)
    {
        Record(nameof(ExtractObjectAsync));
        LastRects = includeRects;
        return Task.FromResult(AlphaMask.Filled(image.Width, image.Height, 255, VisionTier.NpuNative));
    }

    public Task<string> DescribeImageAsync(ImageFrameBuffer image, CancellationToken ct)
    {
        Record(nameof(DescribeImageAsync));
        return Task.FromResult("A test image.");
    }

    public Task<string> SummarizeAsync(string text, CancellationToken ct)
    {
        Record(nameof(SummarizeAsync));
        return Task.FromResult("Summary.");
    }

    public void ReadyAll()
    {
        foreach (var f in Enum.GetValues<WindowsAiFeature>())
        {
            States[f] = WindowsAiReadyState.Ready;
        }
    }

    private void Record(string call)
    {
        Calls.Add(call);
        if (RunFailure is not null)
        {
            throw RunFailure;
        }
    }
}
