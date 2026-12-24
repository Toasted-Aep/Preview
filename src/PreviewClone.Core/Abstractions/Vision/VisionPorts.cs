using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Abstractions.Vision;

/// <summary>On-device AI capabilities (Milestone 3).</summary>
public enum VisionCapability
{
    /// <summary>OCR (Live Text).</summary>
    TextRecognition,

    /// <summary>Remove background.</summary>
    ForegroundExtraction,

    /// <summary>Copy subject / object extraction.</summary>
    ObjectExtraction,

    /// <summary>Alt-text generation.</summary>
    ImageDescription,

    /// <summary>Flat-form field detection.</summary>
    FormLayoutDetection,

    /// <summary>Text summarization (Tier 1 / Copilot+ only; the "Summarize with AI…" menu item).</summary>
    TextSummarization,
}

/// <summary>The execution tier serving a capability.</summary>
public enum VisionTier
{
    /// <summary>Not available.</summary>
    Unavailable,

    /// <summary>Copilot+ NPU Windows AI APIs.</summary>
    NpuNative,

    /// <summary>ONNX Runtime on DirectML (GPU).</summary>
    DirectMlFallback,

    /// <summary>CPU fallback.</summary>
    CpuFallback,
}

/// <summary>The readiness of one capability.</summary>
/// <param name="Capability">The capability.</param>
/// <param name="Tier">The tier that would serve it.</param>
/// <param name="IsReady">Whether it can run now without downloads or setup.</param>
/// <param name="Reason">A user-facing explanation when not ready (or why a lower-quality tier is used).</param>
public sealed record VisionReadiness(VisionCapability Capability, VisionTier Tier, bool IsReady, string? Reason)
{
    /// <summary>
    /// Gets a value indicating whether a model download (after the one-time consent, M3-DESIGN §2) would make the capability
    /// ready or raise it to a better tier.
    /// </summary>
    public bool RequiresDownload { get; init; }

    /// <summary>Gets the size of that download in bytes (0 when none).</summary>
    public long DownloadSizeBytes
    {
        get;
        init => field = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(DownloadSizeBytes), value, "The download size must not be negative.");
    }

    /// <summary>Gets the catalog id of the model involved (serving or to download), or <see langword="null"/>.</summary>
    public string? ModelId { get; init; }

    /// <summary>Gets the SPDX licence identifier of that model (shown in the consent sheet), or <see langword="null"/>.</summary>
    public string? Licence { get; init; }
}

/// <summary>Event data for <see cref="IVisionService.ReadinessChanged"/>.</summary>
/// <param name="capability">The capability whose readiness changed, or <see langword="null"/> when all may have changed.</param>
public sealed class VisionReadinessChangedEventArgs(VisionCapability? capability) : EventArgs
{
    /// <summary>Gets the capability whose readiness changed, or <see langword="null"/> when all may have changed.</summary>
    public VisionCapability? Capability { get; } = capability;
}

/// <summary>
/// The unified Vision Service (Milestone 3). Capability methods route to the first ready tier (NPU → DirectML → CPU,
/// M3-DESIGN §2). Every pixel input is an EXIF-normalised <see cref="ImageFrameBuffer"/>; results are in that buffer's
/// pixel coordinates. The analysis members are default interface members that throw <see cref="NotSupportedException"/>
/// so implementations that predate Milestone 3 (<see cref="NullVisionService"/>) keep compiling.
/// </summary>
public interface IVisionService
{
    /// <summary>Raised when the readiness of a capability changes (model installed/deleted, consent given, NPU model ready).</summary>
    event EventHandler<VisionReadinessChangedEventArgs>? ReadinessChanged
    {
        add { }
        remove { }
    }

    /// <summary>Returns the readiness of a capability.</summary>
    /// <param name="capability">The capability.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The readiness.</returns>
    Task<VisionReadiness> GetReadinessAsync(VisionCapability capability, CancellationToken ct = default);

    /// <summary>Prepares a capability (model download after user consent, NPU model initialization).</summary>
    /// <param name="capability">The capability.</param>
    /// <param name="progress">Receives progress in [0, 1].</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The readiness after preparation.</returns>
    Task<VisionReadiness> EnsureReadyAsync(VisionCapability capability, IProgress<double>? progress = null, CancellationToken ct = default);

    /// <summary>Recognizes text (Live Text). Word and line quads are in source-pixel coordinates of <paramref name="image"/>.</summary>
    /// <param name="image">The image (any pixel format the implementation accepts; BGRA8 and Gray8 at least).</param>
    /// <param name="options">Language and confidence options.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The recognised text.</returns>
    /// <exception cref="NotSupportedException">The capability is not available.</exception>
    Task<OcrResult> RecognizeTextAsync(ImageFrameBuffer image, OcrOptions options, CancellationToken ct = default)
        => throw new NotSupportedException("Text recognition is not supported by this Vision Service.");

    /// <summary>Extracts the foreground (Remove Background): an alpha mask the size of <paramref name="image"/>.</summary>
    /// <param name="image">The image.</param>
    /// <param name="options">Refinement options.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The mask (255 = subject).</returns>
    /// <exception cref="NotSupportedException">The capability is not available.</exception>
    Task<AlphaMask> ExtractForegroundAsync(ImageFrameBuffer image, ForegroundOptions options, CancellationToken ct = default)
        => throw new NotSupportedException("Foreground extraction is not supported by this Vision Service.");

    /// <summary>Extracts the object indicated by a point/box prompt (Copy Subject): an alpha mask the size of <paramref name="image"/>.</summary>
    /// <param name="image">The image.</param>
    /// <param name="prompt">The prompt in source-pixel coordinates.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The mask (255 = object).</returns>
    /// <exception cref="NotSupportedException">The capability is not available.</exception>
    Task<AlphaMask> ExtractObjectAsync(ImageFrameBuffer image, ObjectPrompt prompt, CancellationToken ct = default)
        => throw new NotSupportedException("Object extraction is not supported by this Vision Service.");

    /// <summary>Generates an accessibility description (Alt-Text; Tier 1 only).</summary>
    /// <param name="image">The image.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The description.</returns>
    /// <exception cref="NotSupportedException">The capability is not available.</exception>
    Task<string> DescribeImageAsync(ImageFrameBuffer image, CancellationToken ct = default)
        => throw new NotSupportedException("Image description is not supported by this Vision Service.");

    /// <summary>Detects flat-form fields (underlines, boxes, combs, checkboxes) on a rendered page.</summary>
    /// <param name="page">The page rendered at <see cref="FormDetectOptions.DpiX"/> × <see cref="FormDetectOptions.DpiY"/>.</param>
    /// <param name="options">The render resolution.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The detected fields, bounds in pixels of <paramref name="page"/>.</returns>
    /// <exception cref="NotSupportedException">The capability is not available.</exception>
    Task<IReadOnlyList<DetectedFormField>> DetectFormFieldsAsync(ImageFrameBuffer page, FormDetectOptions options, CancellationToken ct = default)
        => throw new NotSupportedException("Form layout detection is not supported by this Vision Service.");

    /// <summary>Summarizes text (Tier 1 only).</summary>
    /// <param name="text">The text.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The summary.</returns>
    /// <exception cref="NotSupportedException">The capability is not available.</exception>
    Task<string> SummarizeAsync(string text, CancellationToken ct = default)
        => throw new NotSupportedException("Text summarization is not supported by this Vision Service.");
}

/// <summary>
/// The Vision Service used until the Vision layer registers its own: every capability reports
/// <see cref="VisionTier.Unavailable"/> and the analysis members throw <see cref="NotSupportedException"/>.
/// </summary>
public sealed class NullVisionService : IVisionService
{
    /// <summary>The reason reported for every capability.</summary>
    public const string UnavailableReason = "On-device AI features arrive in Milestone 3.";

    /// <summary>Gets a shared instance.</summary>
    public static NullVisionService Instance { get; } = new();

    /// <inheritdoc />
    public Task<VisionReadiness> GetReadinessAsync(VisionCapability capability, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(new VisionReadiness(capability, VisionTier.Unavailable, false, UnavailableReason));
    }

    /// <inheritdoc />
    public Task<VisionReadiness> EnsureReadyAsync(VisionCapability capability, IProgress<double>? progress = null, CancellationToken ct = default)
        => GetReadinessAsync(capability, ct);
}
