using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Documents;

namespace PreviewClone.Vision.WindowsAi;

/// <summary>The Windows AI (Copilot+ NPU) features used by Tier 1.</summary>
internal enum WindowsAiFeature
{
    /// <summary><c>Microsoft.Windows.AI.Imaging.TextRecognizer</c>.</summary>
    TextRecognizer,

    /// <summary><c>Microsoft.Windows.AI.Imaging.ImageObjectExtractor</c> (also serves foreground extraction: WinAppSDK 2.7 has no
    /// <c>ImageForegroundExtractor</c>, so the whole image rectangle is used as hint).</summary>
    ImageObjectExtractor,

    /// <summary><c>Microsoft.Windows.AI.Imaging.ImageDescriptionGenerator</c>.</summary>
    ImageDescriptionGenerator,

    /// <summary><c>Microsoft.Windows.AI.Text.LanguageModel</c> + <c>TextSummarizer</c>.</summary>
    LanguageModel,
}

/// <summary>Mirror of <c>Microsoft.Windows.AI.AIFeatureReadyState</c> (kept free of WinRT types so it can be faked).</summary>
internal enum WindowsAiReadyState
{
    /// <summary>Ready.</summary>
    Ready,

    /// <summary>Supported, model not installed yet (EnsureReadyAsync installs it).</summary>
    NotReady,

    /// <summary>Not supported on this system (no Copilot+ NPU).</summary>
    NotSupportedOnCurrentSystem,

    /// <summary>Turned off by the user or policy.</summary>
    DisabledByUser,

    /// <summary>The app lacks the capability (package identity / <c>systemAIModels</c>).</summary>
    CapabilityMissing,

    /// <summary>The hardware is not compatible.</summary>
    NotCompatibleWithSystemHardware,

    /// <summary>A Windows update is needed.</summary>
    OSUpdateNeeded,
}

/// <summary>
/// The raw Windows AI calls (the thin seam over <c>Microsoft.Windows.AI.*</c>). Implementations may throw anything —
/// <see cref="WindowsAiBackend"/> classifies failures into precise unavailability reasons.
/// </summary>
internal interface IWindowsAiPlatform
{
    /// <summary>Returns the feature's ready state.</summary>
    /// <param name="feature">The feature.</param>
    /// <returns>The state.</returns>
    WindowsAiReadyState GetReadyState(WindowsAiFeature feature);

    /// <summary>Installs/prepares the feature.</summary>
    /// <param name="feature">The feature.</param>
    /// <param name="progress">Progress in [0, 1].</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><see langword="null"/> on success, else the platform's error text.</returns>
    Task<string?> EnsureReadyAsync(WindowsAiFeature feature, IProgress<double>? progress, CancellationToken ct);

    /// <summary>Recognises text (source pixels, tier <see cref="VisionTier.NpuNative"/>).</summary>
    /// <param name="image">The image.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The result.</returns>
    Task<OcrResult> RecognizeTextAsync(ImageFrameBuffer image, CancellationToken ct);

    /// <summary>Extracts the object selected by the hint rectangles/points (source pixels).</summary>
    /// <param name="image">The image.</param>
    /// <param name="includeRects">Rectangles that contain the object.</param>
    /// <param name="includePoints">Points on the object.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The mask.</returns>
    Task<AlphaMask> ExtractObjectAsync(ImageFrameBuffer image, IReadOnlyList<Core.Geometry.PixelRect> includeRects, IReadOnlyList<(int X, int Y)> includePoints, CancellationToken ct);

    /// <summary>Generates an accessible description.</summary>
    /// <param name="image">The image.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The description.</returns>
    Task<string> DescribeImageAsync(ImageFrameBuffer image, CancellationToken ct);

    /// <summary>Summarises text.</summary>
    /// <param name="text">The text.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The summary.</returns>
    Task<string> SummarizeAsync(string text, CancellationToken ct);
}
