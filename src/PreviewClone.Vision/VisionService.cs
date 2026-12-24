using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PreviewClone.Core.Abstractions.Preferences;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Documents;
using PreviewClone.Vision.Forms;
using PreviewClone.Vision.Models;
using PreviewClone.Vision.Ocr;
using PreviewClone.Vision.Onnx;
using PreviewClone.Vision.Segmentation;
using PreviewClone.Vision.WindowsAi;

namespace PreviewClone.Vision;

/// <summary>
/// The unified Vision Service (M3-DESIGN §2). Each capability is routed to the first ready tier:
/// <list type="table">
/// <item><term>TextRecognition</term><description>Windows AI <c>TextRecognizer</c> → <c>Windows.Media.Ocr</c>.</description></item>
/// <item><term>ForegroundExtraction</term><description>Windows AI object extractor (whole-image hint) → ONNX cutout model
/// (DirectML / CPU EP) → classical GrabCut segmentation ("lower quality").</description></item>
/// <item><term>ObjectExtraction</term><description>Windows AI <c>ImageObjectExtractor</c> + hint → ONNX SAM-class model → GrabCut
/// seeded by the prompt.</description></item>
/// <item><term>ImageDescription</term><description>Windows AI <c>ImageDescriptionGenerator</c> only.</description></item>
/// <item><term>FormLayoutDetection</term><description>Line/grid heuristic (always available).</description></item>
/// <item><term>TextSummarization</term><description>Windows AI <c>TextSummarizer</c> only.</description></item>
/// </list>
/// Readiness is cached per capability and refreshed (with <see cref="ReadinessChanged"/>) when a model is installed or deleted,
/// consent or the preferred OCR language changes, or a Tier 1 feature changes state. A tier that fails at run time falls through
/// to the next one. Network errors never throw from <see cref="EnsureReadyAsync"/>; they become readiness reasons.
/// </summary>
public sealed class VisionService : IVisionService, IDisposable
{
    /// <summary>Reason shown for the classical segmentation fallback.</summary>
    public const string LowerQualityReason = "Lower quality (no on-device model). Download the model for cleaner edges.";

    /// <summary>Reason shown when no OCR is available.</summary>
    public const string NoOcrReason = "No text recognition language is installed (Windows Settings › Time & language › Language & region).";

    private readonly VisionOptions _options;
    private readonly WindowsAiBackend _tier1;
    private readonly IOcrBackend? _ocr;
    private readonly ModelManager? _models;
    private readonly OnnxRunner? _onnx;
    private readonly IPreferencesStore? _preferences;
    private readonly ILogger _logger;
    private readonly GrabCutSegmenter _grabCut;
    private readonly FlatFormDetector _formDetector = new();
    private readonly Lock _gate = new();
    private readonly Dictionary<VisionCapability, VisionReadiness> _cache = [];
    private string? _preferredLanguage;
    private bool _disposed;

    /// <summary>Creates the service with the production tiers.</summary>
    /// <param name="options">The options.</param>
    /// <param name="models">The model manager.</param>
    /// <param name="onnx">The ONNX runner.</param>
    /// <param name="preferences">The preferences store (preferred OCR language), optional.</param>
    /// <param name="logger">The logger.</param>
    public VisionService(VisionOptions options, ModelManager models, OnnxRunner onnx, IPreferencesStore? preferences = null, ILogger<VisionService>? logger = null)
        : this(
            options,
            new WindowsAiBackend(options?.EnableWindowsAi == true ? new WindowsAiPlatform() : null, logger: logger),
            new WindowsMediaOcrEngine(),
            models,
            onnx,
            preferences,
            logger)
    {
    }

    internal VisionService(VisionOptions options, WindowsAiBackend tier1, IOcrBackend? ocr, ModelManager? models, OnnxRunner? onnx, IPreferencesStore? preferences, ILogger? logger)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _tier1 = tier1 ?? throw new ArgumentNullException(nameof(tier1));
        _ocr = ocr;
        _models = models;
        _onnx = onnx;
        _preferences = preferences;
        _logger = logger ?? NullLogger.Instance;
        _grabCut = new GrabCutSegmenter(Math.Clamp(options.SegmentationGridSize, 64, 1024));
        _preferredLanguage = preferences?.Current.PreferredOcrLanguage;
        _tier1.StatusChanged += OnTier1StatusChanged;
        if (_models is not null)
        {
            _models.StateChanged += OnModelStateChanged;
            _models.ConsentChanged += OnConsentChanged;
        }

        if (_preferences is not null)
        {
            _preferences.Changed += OnPreferencesChanged;
        }
    }

    /// <inheritdoc />
    public event EventHandler<VisionReadinessChangedEventArgs>? ReadinessChanged;

    /// <inheritdoc />
    public Task<VisionReadiness> GetReadinessAsync(VisionCapability capability, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!Enum.IsDefined(capability))
        {
            throw new ArgumentOutOfRangeException(nameof(capability), capability, "Unknown capability.");
        }

        lock (_gate)
        {
            if (_cache.TryGetValue(capability, out var cached))
            {
                return Task.FromResult(cached);
            }
        }

        return Task.Run(
            () =>
            {
                var readiness = Compute(capability);
                lock (_gate)
                {
                    _cache[capability] = readiness;
                }

                return readiness;
            },
            ct);
    }

    /// <inheritdoc />
    public async Task<VisionReadiness> EnsureReadyAsync(VisionCapability capability, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var readiness = await GetReadinessAsync(capability, ct).ConfigureAwait(false);
        var consented = _models?.Consent == AiDownloadConsent.Granted;
        if (readiness.Tier == VisionTier.NpuNative || !consented)
        {
            return readiness;
        }

        string? failure = null;
        if (_tier1.GetStatus(capability) is { CanInstall: true })
        {
            await _tier1.EnsureReadyAsync(capability, progress, ct).ConfigureAwait(false);
        }
        else if (readiness.RequiresDownload && _models is not null)
        {
            var ids = RequiredModels(capability).Where(e => _models.GetState(e.Descriptor.Id) != ModelInstallState.Installed).ToArray();
            var total = Math.Max(1L, ids.Sum(e => e.Descriptor.SizeBytes));
            long done = 0;
            foreach (var entry in ids)
            {
                var offset = done;
                var size = entry.Descriptor.SizeBytes;
                var partProgress = progress is null ? null : new Progress<double>(p => progress.Report((offset + (p * size)) / total));
                try
                {
                    await _models.DownloadAsync(entry.Descriptor.Id, partProgress, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException or TimeoutException)
                {
                    _logger.LogWarning(ex, "Model download for {Capability} failed.", capability);
                    failure = _models.GetLastError(entry.Descriptor.Id) ?? ex.Message;
                    break;
                }

                done += size;
            }
        }

        Invalidate(capability, raise: false);
        var updated = await GetReadinessAsync(capability, ct).ConfigureAwait(false);
        return failure is null ? updated : updated with { Reason = $"Download failed: {failure} {updated.Reason}".Trim() };
    }

    /// <inheritdoc />
    public async Task<OcrResult> RecognizeTextAsync(ImageFrameBuffer image, OcrOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(options);
        OcrResult? result = null;
        if (_tier1.GetStatus(VisionCapability.TextRecognition).IsReady)
        {
            try
            {
                result = await _tier1.RecognizeTextAsync(image, ct).ConfigureAwait(false);
                result = result with { LanguageTag = result.LanguageTag ?? options.LanguageTag };
            }
            catch (InvalidOperationException ex)
            {
                _logger.LogInformation(ex, "Tier 1 OCR failed; using Windows.Media.Ocr.");
            }
        }

        if (result is null)
        {
            var language = _ocr is null ? null : ResolveOcrLanguage(options.LanguageTag);
            if (_ocr is null || language is null)
            {
                throw new InvalidOperationException(NoOcrReason);
            }

            result = await _ocr.RecognizeAsync(image, language, ct).ConfigureAwait(false);
        }

        return options.MinConfidence > 0 ? result.FilterByConfidence(options.MinConfidence) : result;
    }

    /// <inheritdoc />
    public async Task<AlphaMask> ExtractForegroundAsync(ImageFrameBuffer image, ForegroundOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(options);
        if (_tier1.GetStatus(VisionCapability.ForegroundExtraction).IsReady)
        {
            try
            {
                return await _tier1.ExtractObjectAsync(image, null, ct).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                _logger.LogInformation(ex, "Tier 1 foreground extraction failed; falling back.");
            }
        }

        if (InstalledModel(ModelRole.Cutout) is { } cutout && _onnx is not null)
        {
            try
            {
                var session = _onnx.GetSession(_models!.ModelPath(cutout.Descriptor.Id));
                return await OnnxSegmenter.ExtractForegroundAsync(session, cutout.Descriptor.InputSpec, image, options.Refine, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && IsRecoverable(ex))
            {
                _logger.LogWarning(ex, "ONNX cutout model failed; using classical segmentation.");
            }
        }

        return await Task.Run(() => _grabCut.Extract(image, options.Refine, null, ct), ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<AlphaMask> ExtractObjectAsync(ImageFrameBuffer image, ObjectPrompt prompt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(prompt);
        if (_tier1.GetStatus(VisionCapability.ObjectExtraction).IsReady)
        {
            try
            {
                return await _tier1.ExtractObjectAsync(image, prompt, ct).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                _logger.LogInformation(ex, "Tier 1 object extraction failed; falling back.");
            }
        }

        if (InstalledModel(ModelRole.SamEncoder) is { } encoder && InstalledModel(ModelRole.SamDecoder) is { } decoder && _onnx is not null)
        {
            try
            {
                var enc = _onnx.GetSession(_models!.ModelPath(encoder.Descriptor.Id));
                var dec = _onnx.GetSession(_models.ModelPath(decoder.Descriptor.Id));
                return await OnnxSegmenter.ExtractObjectAsync(enc, encoder.Descriptor.InputSpec, dec, image, prompt, refine: true, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && IsRecoverable(ex))
            {
                _logger.LogWarning(ex, "ONNX SAM model failed; using prompt-seeded classical segmentation.");
            }
        }

        return await Task.Run(() => _grabCut.Extract(image, refine: true, prompt, ct), ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<string> DescribeImageAsync(ImageFrameBuffer image, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        return _tier1.DescribeImageAsync(image, ct);
    }

    /// <inheritdoc />
    public Task<string> SummarizeAsync(string text, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        return _tier1.SummarizeAsync(text, ct);
    }

    /// <inheritdoc />
    /// <remarks>When <see cref="FormDetectOptions.TextLines"/> is <see langword="null"/> the page is recognised with OCR (when
    /// available) so that labels can be found and underlines under existing text are discarded.</remarks>
    public async Task<IReadOnlyList<DetectedFormField>> DetectFormFieldsAsync(ImageFrameBuffer page, FormDetectOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(options);
        var widgets = options.ExistingWidgets ?? [];
        if (options.TextLines is { } known)
        {
            return await DetectFormFieldsAsync(page, options, new FormDetectionContext(known, widgets), ct).ConfigureAwait(false);
        }

        var context = new FormDetectionContext([], widgets);
        try
        {
            var readiness = await GetReadinessAsync(VisionCapability.TextRecognition, ct).ConfigureAwait(false);
            if (readiness.IsReady)
            {
                var text = await RecognizeTextAsync(page, OcrOptions.Default, ct).ConfigureAwait(false);
                context = new FormDetectionContext(text.Lines, widgets);
            }
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogDebug(ex, "No OCR for form labels.");
        }

        return await DetectFormFieldsAsync(page, options, context, ct).ConfigureAwait(false);
    }

    /// <summary>Detects flat-form fields with a known text layer and existing widgets (both in page pixels).</summary>
    /// <param name="page">The rendered page (150–200 DPI recommended).</param>
    /// <param name="options">The DPI of the raster.</param>
    /// <param name="context">The page's text lines and existing AcroForm widget rectangles in page pixels.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The fields in page pixels.</returns>
    public Task<IReadOnlyList<DetectedFormField>> DetectFormFieldsAsync(ImageFrameBuffer page, FormDetectOptions options, FormDetectionContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(context);
        return Task.Run(() => _formDetector.Detect(page, options, context, ct), ct);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _tier1.StatusChanged -= OnTier1StatusChanged;
        if (_models is not null)
        {
            _models.StateChanged -= OnModelStateChanged;
            _models.ConsentChanged -= OnConsentChanged;
        }

        if (_preferences is not null)
        {
            _preferences.Changed -= OnPreferencesChanged;
        }
    }

    private VisionReadiness Compute(VisionCapability capability)
    {
        var t1 = _tier1.GetStatus(capability);
        if (t1.IsReady)
        {
            return new VisionReadiness(capability, VisionTier.NpuNative, true, null);
        }

        switch (capability)
        {
            case VisionCapability.TextRecognition:
                if (_ocr is not null && ResolveOcrLanguage(null) is not null)
                {
                    return new VisionReadiness(capability, VisionTier.CpuFallback, true, null);
                }

                return new VisionReadiness(capability, VisionTier.Unavailable, false, NoOcrReason);

            case VisionCapability.ForegroundExtraction:
                return SegmentationReadiness(capability, [ModelRole.Cutout]);

            case VisionCapability.ObjectExtraction:
                return SegmentationReadiness(capability, [ModelRole.SamEncoder, ModelRole.SamDecoder]);

            case VisionCapability.FormLayoutDetection:
                return new VisionReadiness(capability, VisionTier.CpuFallback, true, null);

            default:
                return new VisionReadiness(capability, VisionTier.Unavailable, false, t1.Reason);
        }
    }

    private VisionReadiness SegmentationReadiness(VisionCapability capability, ModelRole[] roles)
    {
        var entries = RequiredModels(capability);
        var onnxUsable = _onnx is not null && OnnxRunner.IsRuntimeAvailable && entries.Count == roles.Length;
        if (onnxUsable && entries.All(e => _models!.GetState(e.Descriptor.Id) == ModelInstallState.Installed))
        {
            var tier = _onnx!.PrefersDirectML ? VisionTier.DirectMlFallback : VisionTier.CpuFallback;
            return new VisionReadiness(capability, tier, true, null) { ModelId = entries[0].Descriptor.Id, Licence = entries[0].Descriptor.Licence };
        }

        var readiness = new VisionReadiness(capability, VisionTier.CpuFallback, true, LowerQualityReason);
        if (onnxUsable)
        {
            readiness = readiness with
            {
                RequiresDownload = true,
                DownloadSizeBytes = entries.Where(e => _models!.GetState(e.Descriptor.Id) != ModelInstallState.Installed).Sum(e => e.Descriptor.SizeBytes),
                ModelId = entries[0].Descriptor.Id,
                Licence = entries[0].Descriptor.Licence,
            };
        }

        return readiness;
    }

    private IReadOnlyList<ModelCatalogEntry> RequiredModels(VisionCapability capability)
    {
        if (_models is null)
        {
            return [];
        }

        ModelRole[] roles = capability switch
        {
            VisionCapability.ForegroundExtraction => [ModelRole.Cutout],
            VisionCapability.ObjectExtraction => [ModelRole.SamEncoder, ModelRole.SamDecoder],
            _ => [],
        };
        return roles.Select(r => _models.Catalog.FirstWithRole(r)).OfType<ModelCatalogEntry>().ToArray();
    }

    private ModelCatalogEntry? InstalledModel(ModelRole role)
    {
        if (_models is null || !OnnxRunner.IsRuntimeAvailable || _models.Catalog.FirstWithRole(role) is not { } entry)
        {
            return null;
        }

        return _models.GetState(entry.Descriptor.Id) == ModelInstallState.Installed ? entry : null;
    }

    private string? ResolveOcrLanguage(string? requested)
    {
        if (_ocr is WindowsMediaOcrEngine windows)
        {
            return windows.ResolveLanguageFor(requested, _preferredLanguage);
        }

        return _ocr is null ? null : WindowsMediaOcrEngine.ResolveLanguage(_ocr.AvailableLanguages, [requested, _preferredLanguage]);
    }

    private static bool IsRecoverable(Exception ex)
        => ex is Microsoft.ML.OnnxRuntime.OnnxRuntimeException or InvalidOperationException or IOException or UnauthorizedAccessException
            or KeyNotFoundException or IndexOutOfRangeException or ArgumentException or NotSupportedException;

    private void Invalidate(VisionCapability? capability, bool raise)
    {
        lock (_gate)
        {
            if (capability is { } c)
            {
                _cache.Remove(c);
            }
            else
            {
                _cache.Clear();
            }
        }

        if (raise)
        {
            ReadinessChanged?.Invoke(this, new VisionReadinessChangedEventArgs(capability));
        }
    }

    private void OnTier1StatusChanged(object? sender, VisionCapability? capability)
    {
        if (capability is VisionCapability.ForegroundExtraction or VisionCapability.ObjectExtraction)
        {
            Invalidate(VisionCapability.ForegroundExtraction, raise: true);
            Invalidate(VisionCapability.ObjectExtraction, raise: true);
        }
        else
        {
            Invalidate(capability, raise: true);
        }
    }

    /// <summary>Gives the memory of the models back while nobody uses them. A task that still runs keeps its model until it is done.</summary>
    public void ReleaseMemory() => _onnx?.UnloadAll();

    private void OnModelStateChanged(object? sender, ModelStateChangedEventArgs e)
    {
        if (e.State == ModelInstallState.Downloading)
        {
            return;
        }

        if (e.State != ModelInstallState.Installed && _models is not null)
        {
            try
            {
                _onnx?.Unload(_models.ModelPath(e.ModelId));
            }
            catch (KeyNotFoundException)
            {
                // Not a catalog model.
            }
        }

        var role = _models?.Catalog.Find(e.ModelId)?.Role;
        Invalidate(role == ModelRole.Cutout ? VisionCapability.ForegroundExtraction : role is null ? null : VisionCapability.ObjectExtraction, raise: true);
    }

    private void OnConsentChanged(object? sender, EventArgs e) => Invalidate(null, raise: true);

    private void OnPreferencesChanged(object? sender, PreviewPreferences preferences)
    {
        if (!string.Equals(preferences.PreferredOcrLanguage, _preferredLanguage, StringComparison.OrdinalIgnoreCase))
        {
            _preferredLanguage = preferences.PreferredOcrLanguage;
            Invalidate(VisionCapability.TextRecognition, raise: true);
        }
    }
}
