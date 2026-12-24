using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using PreviewClone.App.Helpers;
using PreviewClone.Core.Abstractions.Preferences;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Vision.Models;

namespace PreviewClone.App.Ai;

/// <summary>
/// The App side of the Vision Service (M3-DESIGN §2, §9): caches capability readiness for menus and tooltips, follows
/// <see cref="IVisionService.ReadinessChanged"/> and model state changes, and runs the one-time model consent and download
/// flow (consent sheet → progress sheet). One instance per process (shared by every window).
/// </summary>
internal sealed class AiShell : IDisposable
{
    private static readonly VisionCapability[] AllCapabilities = Enum.GetValues<VisionCapability>();
    private readonly ConcurrentDictionary<VisionCapability, VisionReadiness> _readiness = new();
    private readonly IPreferencesStore _preferences;
    private readonly ModelManager? _modelManager;
    private readonly ILogger _logger;
    private int _refreshing;
    private bool _disposed;

    /// <summary>Initializes a new instance of the <see cref="AiShell"/> class.</summary>
    /// <param name="vision">The Vision Service.</param>
    /// <param name="models">The model manager, or <see langword="null"/> when the Vision layer has none.</param>
    /// <param name="modelManager">The concrete model manager (consent, last error), or <see langword="null"/>.</param>
    /// <param name="preferences">The preferences store (consent, Live Text).</param>
    /// <param name="logger">The logger.</param>
    public AiShell(IVisionService vision, IModelManager? models, ModelManager? modelManager, IPreferencesStore preferences, ILogger<AiShell> logger)
    {
        Vision = vision ?? throw new ArgumentNullException(nameof(vision));
        Models = models;
        _modelManager = modelManager;
        _preferences = preferences ?? throw new ArgumentNullException(nameof(preferences));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        Vision.ReadinessChanged += OnReadinessChanged;
        if (Models is not null)
        {
            Models.StateChanged += OnModelStateChanged;
        }

        _ = RefreshAsync();
    }

    /// <summary>Raised (on any thread) when a capability's readiness or a model's install state changed.</summary>
    public event EventHandler? Changed;

    /// <summary>Raised (on any thread) while a model download runs: the overall fraction 0–1, or <see langword="null"/> when it ended.</summary>
    public event EventHandler<double?>? DownloadProgressChanged;

    /// <summary>Gets the Vision Service.</summary>
    public IVisionService Vision { get; }

    /// <summary>Gets the model manager, or <see langword="null"/>.</summary>
    public IModelManager? Models { get; }

    /// <summary>Gets the user's model download consent (asked once).</summary>
    public AiDownloadConsent Consent => _modelManager?.Consent ?? _preferences.Current.AiDownloadConsent;

    /// <summary>Gets the name of the model being downloaded, or <see langword="null"/>.</summary>
    public string? DownloadingModel { get; private set; }

    /// <summary>Returns the cached readiness of a capability, or <see langword="null"/> before the first query completed.</summary>
    /// <param name="capability">The capability.</param>
    /// <returns>The readiness.</returns>
    public VisionReadiness? GetCached(VisionCapability capability) => _readiness.TryGetValue(capability, out var r) ? r : null;

    /// <summary>Returns whether a capability is ready right now (cached; <see langword="false"/> before the first query).</summary>
    /// <param name="capability">The capability.</param>
    /// <returns>Whether ready.</returns>
    public bool IsReady(VisionCapability capability) => GetCached(capability)?.IsReady == true;

    /// <summary>Queries (and caches) a capability's readiness; never throws.</summary>
    /// <param name="capability">The capability.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The readiness.</returns>
    public async Task<VisionReadiness> GetReadinessAsync(VisionCapability capability, CancellationToken ct = default)
    {
        try
        {
            var readiness = await Vision.GetReadinessAsync(capability, ct).ConfigureAwait(false);
            Store(readiness);
            return readiness;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Querying the readiness of {Capability} failed.", capability);
            var failed = new VisionReadiness(capability, VisionTier.Unavailable, false, "The on-device AI service is not available.");
            Store(failed);
            return failed;
        }
    }

    /// <summary>Refreshes the readiness of every capability (coalesced).</summary>
    /// <returns>A task.</returns>
    public async Task RefreshAsync()
    {
        if (Interlocked.Exchange(ref _refreshing, 1) == 1)
        {
            return;
        }

        try
        {
            foreach (var capability in AllCapabilities)
            {
                await GetReadinessAsync(capability).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Refreshing AI readiness failed.");
        }
        finally
        {
            Volatile.Write(ref _refreshing, 0);
        }

        RaiseChanged();
    }

    /// <summary>Returns the catalog models a capability can use (empty when it needs none).</summary>
    /// <param name="capability">The capability.</param>
    /// <returns>The models.</returns>
    public IReadOnlyList<ModelDescriptor> ModelsFor(VisionCapability capability)
        => Models?.GetModels().Where(m => m.Capability == capability).ToArray() ?? [];

    /// <summary>Returns the last download error of a model, or <see langword="null"/>.</summary>
    /// <param name="modelId">The model id.</param>
    /// <returns>The error.</returns>
    public string? GetLastError(string modelId) => _modelManager?.GetLastError(modelId);

    /// <summary>
    /// Makes a capability as good as the user allows before it runs: when a model download would improve it and the user has
    /// never been asked, the one-time consent sheet appears (model name, size, licence, source host; Download / Not now);
    /// "Download" records consent and downloads with a cancellable progress sheet. Never throws for network errors (the
    /// returned readiness carries the reason).
    /// </summary>
    /// <param name="capability">The capability about to run.</param>
    /// <param name="root">The XAML root for the sheets.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The readiness to run with.</returns>
    public async Task<VisionReadiness> PrepareAsync(VisionCapability capability, XamlRoot root, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(root);
        var readiness = await GetReadinessAsync(capability, ct).ConfigureAwait(true);
        if (!readiness.RequiresDownload || Consent != AiDownloadConsent.Unknown || Models is null)
        {
            return readiness;
        }

        var models = MissingModels(capability);
        if (models.Count == 0)
        {
            return readiness;
        }

        var choice = await AiSheets.ShowConsentAsync(root, models).ConfigureAwait(true);
        await SetConsentAsync(choice ? AiDownloadConsent.Granted : AiDownloadConsent.Declined).ConfigureAwait(true);
        if (!choice)
        {
            return readiness;
        }

        return await DownloadAsync(capability, root, ct).ConfigureAwait(true);
    }

    /// <summary>Downloads the models a capability is missing behind a cancellable progress sheet (consent must be granted).</summary>
    /// <param name="capability">The capability.</param>
    /// <param name="root">The XAML root for the progress sheet.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The readiness afterwards.</returns>
    public async Task<VisionReadiness> DownloadAsync(VisionCapability capability, XamlRoot root, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(root);
        var models = MissingModels(capability);
        if (models.Count == 0)
        {
            return await GetReadinessAsync(capability, ct).ConfigureAwait(true);
        }

        VisionReadiness? result = null;
        var title = models.Count == 1 ? $"Downloading {models[0].Name}" : "Downloading on-device AI models";
        var completed = await AiSheets.RunWithProgressAsync(
            root,
            title,
            $"{Views.Sheets.FormatBytes(models.Sum(m => m.SizeBytes))} from {string.Join(", ", models.Select(m => m.Uri.Host).Distinct())}. You can keep working; Cancel stops the download.",
            async (progress, token) =>
            {
                DownloadingModel = models[0].Name;
                var relay = new Progress<double>(p =>
                {
                    progress.Report(p);
                    DownloadProgressChanged?.Invoke(this, p);
                });
                try
                {
                    result = await Vision.EnsureReadyAsync(capability, relay, token).ConfigureAwait(false);
                }
                finally
                {
                    DownloadingModel = null;
                    DownloadProgressChanged?.Invoke(this, null);
                }
            },
            ct).ConfigureAwait(true);
        if (!completed)
        {
            _logger.LogInformation("The model download for {Capability} was cancelled.", capability);
        }

        var readiness = await GetReadinessAsync(capability, ct).ConfigureAwait(true);
        RaiseChanged();
        if (result is { Reason: { } reason } && reason.StartsWith("Download failed", StringComparison.Ordinal))
        {
            await AiSheets.ShowMessageAsync(root, "The model couldn’t be downloaded", reason + " The feature keeps working with the built-in fallback.").ConfigureAwait(true);
        }

        return readiness;
    }

    /// <summary>Downloads one catalog model (Settings › On-device AI › Download), recording consent first.</summary>
    /// <param name="model">The model.</param>
    /// <param name="root">The XAML root for the progress sheet.</param>
    /// <returns>A task.</returns>
    public async Task DownloadModelAsync(ModelDescriptor model, XamlRoot root)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (Models is null)
        {
            return;
        }

        if (Consent != AiDownloadConsent.Granted)
        {
            if (!await AiSheets.ShowConsentAsync(root, [model]).ConfigureAwait(true))
            {
                return;
            }

            await SetConsentAsync(AiDownloadConsent.Granted).ConfigureAwait(true);
        }

        string? failure = null;
        await AiSheets.RunWithProgressAsync(
            root,
            $"Downloading {model.Name}",
            $"{Views.Sheets.FormatBytes(model.SizeBytes)} from {model.Uri.Host}.",
            async (progress, token) =>
            {
                DownloadingModel = model.Name;
                try
                {
                    await Models.DownloadAsync(model.Id, new Progress<double>(p =>
                    {
                        progress.Report(p);
                        DownloadProgressChanged?.Invoke(this, p);
                    }), token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException or TimeoutException)
                {
                    failure = GetLastError(model.Id) ?? ex.Message;
                }
                finally
                {
                    DownloadingModel = null;
                    DownloadProgressChanged?.Invoke(this, null);
                }
            }).ConfigureAwait(true);
        await RefreshAsync().ConfigureAwait(true);
        if (failure is not null)
        {
            await AiSheets.ShowMessageAsync(root, "The model couldn’t be downloaded", failure).ConfigureAwait(true);
        }
    }

    /// <summary>Deletes an installed model (Settings › On-device AI › Delete).</summary>
    /// <param name="modelId">The model id.</param>
    public void DeleteModel(string modelId)
    {
        try
        {
            Models?.Delete(modelId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Deleting model {Model} failed.", modelId);
        }

        _ = RefreshAsync();
    }

    /// <summary>Records the user's consent choice (also resets it from Settings).</summary>
    /// <param name="consent">The choice.</param>
    /// <returns>A task.</returns>
    public async Task SetConsentAsync(AiDownloadConsent consent)
    {
        try
        {
            if (_modelManager is not null)
            {
                await _modelManager.SetConsentAsync(consent).ConfigureAwait(false);
            }
            else
            {
                await _preferences.SaveAsync((_preferences.Current with { AiDownloadConsent = consent }).Sanitize()).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Saving the AI download consent failed.");
        }

        RaiseChanged();
    }

    /// <summary>
    /// Describes a readiness for a tooltip or a disabled entry: the precise reason when unavailable, the tier when ready
    /// ("On-device (NPU)", "GPU (DirectML)", "Built-in (lower quality)").
    /// </summary>
    /// <param name="readiness">The readiness, or <see langword="null"/> while unknown.</param>
    /// <returns>The text.</returns>
    public static string Describe(VisionReadiness? readiness)
    {
        if (readiness is null)
        {
            return "Checking on-device AI…";
        }

        if (!readiness.IsReady)
        {
            return readiness.Reason ?? "Not available on this PC.";
        }

        var tier = TierName(readiness.Tier);
        return string.IsNullOrWhiteSpace(readiness.Reason) ? tier : $"{tier}. {readiness.Reason}";
    }

    /// <summary>Returns a short user-facing name of a tier.</summary>
    /// <param name="tier">The tier.</param>
    /// <returns>The name.</returns>
    public static string TierName(VisionTier tier) => tier switch
    {
        VisionTier.NpuNative => "On-device AI (NPU)",
        VisionTier.DirectMlFallback => "On-device model (GPU)",
        VisionTier.CpuFallback => "Built-in (CPU)",
        _ => "Unavailable",
    };

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Vision.ReadinessChanged -= OnReadinessChanged;
        if (Models is not null)
        {
            Models.StateChanged -= OnModelStateChanged;
        }
    }

    private IReadOnlyList<ModelDescriptor> MissingModels(VisionCapability capability)
        => Models is null ? [] : ModelsFor(capability).Where(m => Models.GetState(m.Id) != ModelInstallState.Installed).ToArray();

    private void Store(VisionReadiness readiness)
    {
        var previous = GetCached(readiness.Capability);
        _readiness[readiness.Capability] = readiness;
        if (previous is not null && previous != readiness)
        {
            RaiseChanged();
        }
    }

    private void OnReadinessChanged(object? sender, VisionReadinessChangedEventArgs e)
    {
        if (e.Capability is { } capability)
        {
            _ = GetReadinessAsync(capability);
        }
        else
        {
            _ = RefreshAsync();
        }
    }

    private void OnModelStateChanged(object? sender, ModelStateChangedEventArgs e)
    {
        if (e.State != ModelInstallState.Downloading)
        {
            _ = RefreshAsync();
        }

        RaiseChanged();
    }

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "An AI readiness subscriber failed.");
        }
    }
}
