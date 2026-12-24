using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Vision.WindowsAi;

/// <summary>The Tier 1 status of one capability.</summary>
/// <param name="IsReady">Whether the feature can run now.</param>
/// <param name="CanInstall">Whether <c>EnsureReadyAsync</c> could make it ready (supported, model not installed).</param>
/// <param name="Reason">Why it is not ready (user-facing), or <see langword="null"/>.</param>
internal sealed record WindowsAiStatus(bool IsReady, bool CanInstall, string? Reason)
{
    /// <summary>The ready status.</summary>
    public static WindowsAiStatus Ready { get; } = new(true, false, null);

    /// <summary>Creates an unavailable status.</summary>
    /// <param name="reason">The reason.</param>
    /// <returns>The status.</returns>
    public static WindowsAiStatus Unavailable(string reason) => new(false, false, reason);
}

/// <summary>
/// Defensive Tier 1 adapter (M3-DESIGN §0): wraps <see cref="IWindowsAiPlatform"/> so that a missing Windows App SDK runtime,
/// a missing Copilot+ NPU, missing package identity or a model that is not installed become precise
/// <see cref="WindowsAiStatus"/> reasons instead of exceptions. Statuses are cached per feature until
/// <see cref="Invalidate"/>, a successful <see cref="EnsureReadyAsync"/> or a failed run.
/// </summary>
internal sealed partial class WindowsAiBackend
{
    /// <summary>Reason: the process has no Windows AI runtime.</summary>
    public const string NoRuntimeReason = "Needs the Windows App SDK AI runtime, which is not available in this process.";

    /// <summary>Reason: no Copilot+ PC.</summary>
    public const string NoCopilotPcReason = "Needs a Copilot+ PC (NPU).";

    /// <summary>Reason: no package identity.</summary>
    public const string NoIdentityReason = "Needs package identity (the app must run as a packaged or sparse-packaged app).";

    /// <summary>Reason: model not installed.</summary>
    public const string NotInstalledReason = "The on-device model is not installed yet.";

    /// <summary>Reason: disabled by the user.</summary>
    public const string DisabledReason = "Turned off in Windows Settings › Privacy & security.";

    /// <summary>Reason: OS update needed.</summary>
    public const string OsUpdateReason = "Needs a newer version of Windows 11.";

    /// <summary>Reason: not part of Tier 1.</summary>
    public const string NotOfferedReason = "Not offered by the Windows AI APIs.";

    /// <summary>Reason: turned off by configuration.</summary>
    public const string DisabledByOptionsReason = "Windows AI is turned off in the Vision options.";

    private readonly IWindowsAiPlatform? _platform;
    private readonly Func<bool> _hasPackageIdentity;
    private readonly Func<bool> _isOsSupported;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private readonly Dictionary<WindowsAiFeature, WindowsAiStatus> _cache = [];

    /// <summary>Creates the adapter.</summary>
    /// <param name="platform">The platform calls, or <see langword="null"/> to report Tier 1 as turned off.</param>
    /// <param name="hasPackageIdentity">Whether the process has package identity.</param>
    /// <param name="isOsSupported">Whether the OS can host the Windows AI APIs (Windows 11 24H2+).</param>
    /// <param name="logger">The logger.</param>
    public WindowsAiBackend(IWindowsAiPlatform? platform, Func<bool>? hasPackageIdentity = null, Func<bool>? isOsSupported = null, ILogger? logger = null)
    {
        _platform = platform;
        _hasPackageIdentity = hasPackageIdentity ?? HasPackageIdentity;
        _isOsSupported = isOsSupported ?? (() => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100));
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>Raised when a cached status changed (install finished, run failed).</summary>
    public event EventHandler<VisionCapability?>? StatusChanged;

    /// <summary>Maps a capability to its Tier 1 feature.</summary>
    /// <param name="capability">The capability.</param>
    /// <returns>The feature, or <see langword="null"/> when Tier 1 does not offer it.</returns>
    public static WindowsAiFeature? FeatureFor(VisionCapability capability) => capability switch
    {
        VisionCapability.TextRecognition => WindowsAiFeature.TextRecognizer,
        VisionCapability.ForegroundExtraction or VisionCapability.ObjectExtraction => WindowsAiFeature.ImageObjectExtractor,
        VisionCapability.ImageDescription => WindowsAiFeature.ImageDescriptionGenerator,
        VisionCapability.TextSummarization => WindowsAiFeature.LanguageModel,
        _ => null,
    };

    /// <summary>Returns the (cached) status of a capability.</summary>
    /// <param name="capability">The capability.</param>
    /// <returns>The status.</returns>
    public WindowsAiStatus GetStatus(VisionCapability capability)
    {
        if (FeatureFor(capability) is not { } feature)
        {
            return WindowsAiStatus.Unavailable(NotOfferedReason);
        }

        lock (_gate)
        {
            if (_cache.TryGetValue(feature, out var cached))
            {
                return cached;
            }
        }

        var status = Probe(feature);
        lock (_gate)
        {
            _cache[feature] = status;
        }

        return status;
    }

    /// <summary>Prepares a capability (installs the model through Windows when supported).</summary>
    /// <param name="capability">The capability.</param>
    /// <param name="progress">Progress.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The resulting status.</returns>
    public async Task<WindowsAiStatus> EnsureReadyAsync(VisionCapability capability, IProgress<double>? progress, CancellationToken ct)
    {
        var status = GetStatus(capability);
        if (status.IsReady || !status.CanInstall || FeatureFor(capability) is not { } feature || _platform is null)
        {
            return status;
        }

        WindowsAiStatus result;
        try
        {
            var error = await _platform.EnsureReadyAsync(feature, progress, ct).ConfigureAwait(false);
            result = error is null ? Probe(feature) : status with { Reason = error };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (IsPlatformFailure(ex))
        {
            result = Classify(ex);
        }

        Update(feature, result, capability);
        return result;
    }

    /// <summary>Runs Tier 1 text recognition.</summary>
    /// <param name="image">The image.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The result.</returns>
    public Task<OcrResult> RecognizeTextAsync(ImageFrameBuffer image, CancellationToken ct)
        => RunAsync(VisionCapability.TextRecognition, p => p.RecognizeTextAsync(image, ct));

    /// <summary>Runs Tier 1 object extraction: the prompt's box and points as hints, or the whole image as the include
    /// rectangle when there is no prompt (foreground extraction).</summary>
    /// <param name="image">The image.</param>
    /// <param name="prompt">The prompt, or <see langword="null"/> for the whole foreground.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The mask.</returns>
    public Task<AlphaMask> ExtractObjectAsync(ImageFrameBuffer image, ObjectPrompt? prompt, CancellationToken ct)
    {
        var (rects, points) = BuildHint(image.Width, image.Height, prompt);
        return RunAsync(prompt is null ? VisionCapability.ForegroundExtraction : VisionCapability.ObjectExtraction, p => p.ExtractObjectAsync(image, rects, points, ct));
    }

    /// <summary>Runs Tier 1 image description.</summary>
    /// <param name="image">The image.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The description.</returns>
    public Task<string> DescribeImageAsync(ImageFrameBuffer image, CancellationToken ct)
        => RunAsync(VisionCapability.ImageDescription, p => p.DescribeImageAsync(image, ct));

    /// <summary>Runs Tier 1 summarization.</summary>
    /// <param name="text">The text.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The summary.</returns>
    public Task<string> SummarizeAsync(string text, CancellationToken ct)
        => RunAsync(VisionCapability.TextSummarization, p => p.SummarizeAsync(text, ct));

    /// <summary>Drops the cached statuses.</summary>
    public void Invalidate()
    {
        lock (_gate)
        {
            _cache.Clear();
        }
    }

    /// <summary>Builds the object-extractor hint in source pixels (clamped to the image).</summary>
    /// <param name="width">The image width.</param>
    /// <param name="height">The image height.</param>
    /// <param name="prompt">The prompt.</param>
    /// <returns>Include rectangles and points.</returns>
    internal static (IReadOnlyList<PixelRect> Rects, IReadOnlyList<(int X, int Y)> Points) BuildHint(int width, int height, ObjectPrompt? prompt)
    {
        if (prompt is null)
        {
            return ([new PixelRect(0, 0, width, height)], []);
        }

        var points = prompt.Points.Select(p => ((int)Math.Clamp(Math.Round(p.X), 0, width - 1), (int)Math.Clamp(Math.Round(p.Y), 0, height - 1))).ToArray();
        if (prompt.Box is not { } box)
        {
            return ([], points);
        }

        var b = box.Normalize();
        var x0 = (int)Math.Clamp(Math.Floor(b.X), 0, width - 1);
        var y0 = (int)Math.Clamp(Math.Floor(b.Y), 0, height - 1);
        var x1 = (int)Math.Clamp(Math.Ceiling(b.Right), x0 + 1, width);
        var y1 = (int)Math.Clamp(Math.Ceiling(b.Bottom), y0 + 1, height);
        return ([new PixelRect(x0, y0, x1 - x0, y1 - y0)], points);
    }

    private async Task<T> RunAsync<T>(VisionCapability capability, Func<IWindowsAiPlatform, Task<T>> run)
    {
        var status = GetStatus(capability);
        if (!status.IsReady || _platform is null)
        {
            throw new InvalidOperationException(status.Reason ?? NotInstalledReason);
        }

        try
        {
            return await run(_platform).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (IsPlatformFailure(ex))
        {
            _logger.LogWarning(ex, "Windows AI {Capability} failed; falling back.", capability);
            var failed = Classify(ex);
            Update(FeatureFor(capability)!.Value, failed.IsReady ? WindowsAiStatus.Unavailable(ex.Message) : failed, capability);
            throw new InvalidOperationException(failed.Reason ?? ex.Message, ex);
        }
    }

    private WindowsAiStatus Probe(WindowsAiFeature feature)
    {
        if (_platform is null)
        {
            return WindowsAiStatus.Unavailable(DisabledByOptionsReason);
        }

        if (!_isOsSupported())
        {
            return WindowsAiStatus.Unavailable(OsUpdateReason);
        }

        try
        {
            return FromReadyState(_platform.GetReadyState(feature), _hasPackageIdentity());
        }
        catch (Exception ex) when (IsPlatformFailure(ex))
        {
            _logger.LogDebug(ex, "Windows AI {Feature} ready-state probe failed.", feature);
            return Classify(ex);
        }
    }

    /// <summary>Maps a ready state to a status.</summary>
    /// <param name="state">The state.</param>
    /// <param name="hasIdentity">Whether the process has package identity.</param>
    /// <returns>The status.</returns>
    internal static WindowsAiStatus FromReadyState(WindowsAiReadyState state, bool hasIdentity) => state switch
    {
        WindowsAiReadyState.Ready => WindowsAiStatus.Ready,
        WindowsAiReadyState.NotReady => new WindowsAiStatus(false, true, NotInstalledReason),
        WindowsAiReadyState.DisabledByUser => WindowsAiStatus.Unavailable(DisabledReason),
        WindowsAiReadyState.CapabilityMissing => WindowsAiStatus.Unavailable(hasIdentity ? "The app package lacks the systemAIModels capability." : NoIdentityReason),
        WindowsAiReadyState.OSUpdateNeeded => WindowsAiStatus.Unavailable(OsUpdateReason),
        _ => WindowsAiStatus.Unavailable(NoCopilotPcReason),
    };

    private WindowsAiStatus Classify(Exception ex) => ex switch
    {
        FileNotFoundException or FileLoadException or TypeLoadException or BadImageFormatException or MissingMethodException
            => WindowsAiStatus.Unavailable(NoRuntimeReason),
        UnauthorizedAccessException => WindowsAiStatus.Unavailable(_hasPackageIdentity() ? DisabledReason : NoIdentityReason),
        COMException { HResult: unchecked((int)0x80040154) } => WindowsAiStatus.Unavailable(NoRuntimeReason), // REGDB_E_CLASSNOTREG
        COMException { HResult: unchecked((int)0x80073D54) } => WindowsAiStatus.Unavailable(NoIdentityReason), // APPMODEL_ERROR_NO_PACKAGE
        COMException { HResult: unchecked((int)0x80070005) } => WindowsAiStatus.Unavailable(_hasPackageIdentity() ? DisabledReason : NoIdentityReason), // E_ACCESSDENIED
        _ => WindowsAiStatus.Unavailable(NoCopilotPcReason),
    };

    private static bool IsPlatformFailure(Exception ex)
        => ex is COMException or TypeLoadException or FileNotFoundException or FileLoadException or BadImageFormatException
            or MissingMethodException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException
            or PlatformNotSupportedException or ArgumentException or InvalidCastException or EntryPointNotFoundException or DllNotFoundException;

    private void Update(WindowsAiFeature feature, WindowsAiStatus status, VisionCapability capability)
    {
        bool changed;
        lock (_gate)
        {
            changed = !_cache.TryGetValue(feature, out var old) || old != status;
            _cache[feature] = status;
        }

        if (changed)
        {
            StatusChanged?.Invoke(this, capability);
        }
    }

    private static bool HasPackageIdentity()
    {
        try
        {
            uint length = 0;
            return GetCurrentPackageFullName(ref length, 0) != AppModelErrorNoPackage;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            return false;
        }
    }

    private const int AppModelErrorNoPackage = 15700;

    [LibraryImport("kernel32.dll")]
    private static partial int GetCurrentPackageFullName(ref uint packageFullNameLength, nint packageFullName);
}
