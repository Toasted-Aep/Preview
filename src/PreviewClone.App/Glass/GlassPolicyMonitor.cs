using Microsoft.Extensions.Logging;
using Microsoft.Windows.System.Power;
using PreviewClone.Core.Abstractions.Preferences;
using PreviewClone.Core.Session;
using Windows.UI.ViewManagement;

namespace PreviewClone.App.Glass;

/// <summary>
/// Tracks the system signals that decide between glass and solid chrome (SPEC §3 accessibility &amp; power fallbacks):
/// <c>UISettings.AdvancedEffectsEnabled</c> (transparency effects), High Contrast and Energy Saver, plus the Liquid Glass
/// intensity preference. Raises <see cref="PolicyChanged"/> on an arbitrary thread.
/// </summary>
public sealed class GlassPolicyMonitor : IDisposable
{
    private readonly ILogger<GlassPolicyMonitor> _logger;
    private readonly IPreferencesStore _preferences;
    private readonly UISettings _uiSettings = new();
    private readonly AccessibilitySettings _accessibility = new();
    private LiquidGlassPolicy _policy = LiquidGlassPolicy.Default;
    private bool _started;

    /// <summary>Initializes the monitor.</summary>
    /// <param name="preferences">The preferences store (intensity).</param>
    /// <param name="logger">The logger.</param>
    public GlassPolicyMonitor(IPreferencesStore preferences, ILogger<GlassPolicyMonitor> logger)
    {
        _preferences = preferences;
        _logger = logger;
    }

    /// <summary>Raised after <see cref="Policy"/> changed (any thread).</summary>
    public event EventHandler? PolicyChanged;

    /// <summary>
    /// Gets or sets a forced transparency-effects value (test/screenshot switch <c>--no-transparency</c>), or
    /// <see langword="null"/> to follow the system setting. Takes effect on the next <see cref="Refresh"/>.
    /// </summary>
    public bool? TransparencyOverride { get; set; }

    /// <summary>
    /// Gets or sets a forced Liquid Glass intensity in [0, 1] (test/screenshot switch <c>--glass-intensity</c>), or
    /// <see langword="null"/> to use the preference. Takes effect on the next <see cref="Refresh"/>.
    /// </summary>
    public double? IntensityOverride { get; set; }

    /// <summary>Gets the current policy.</summary>
    public LiquidGlassPolicy Policy => Volatile.Read(ref _policy);

    /// <summary>Starts listening (idempotent). Call on the UI thread.</summary>
    public void Start()
    {
        if (_started)
        {
            return;
        }

        _started = true;
        try
        {
            _uiSettings.AdvancedEffectsEnabledChanged += OnSystemSignalChanged;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            _logger.LogInformation(ex, "Transparency-effects notifications are unavailable; the policy is refreshed on activation.");
        }

        try
        {
            // Unpackaged desktop apps get ERROR_NOT_FOUND here; the policy is then refreshed on window activation.
            _accessibility.HighContrastChanged += OnSystemSignalChanged;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            _logger.LogInformation("High-contrast notifications are unavailable ({Message}); the policy is refreshed on activation.", ex.Message);
        }
        try
        {
            PowerManager.EnergySaverStatusChanged += OnEnergySaverChanged;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException or TypeInitializationException)
        {
            _logger.LogWarning(ex, "Energy Saver notifications are unavailable; assuming Energy Saver is off.");
        }

        _preferences.Changed += OnPreferencesChanged;
        Refresh();
    }

    /// <summary>Re-reads every signal and raises <see cref="PolicyChanged"/> when the policy changed.</summary>
    public void Refresh()
    {
        var transparency = TransparencyOverride ?? SafeRead(() => _uiSettings.AdvancedEffectsEnabled, true);
        var highContrast = SafeRead(() => _accessibility.HighContrast, false);
        var energySaver = SafeRead(() => PowerManager.EnergySaverStatus == EnergySaverStatus.On, false);
        var next = new LiquidGlassPolicy(transparency, highContrast, energySaver, (float)(IntensityOverride ?? _preferences.Current.LiquidGlassIntensity));
        var previous = Interlocked.Exchange(ref _policy, next);
        if (!Equals(previous, next))
        {
            _logger.LogInformation(
                "Glass policy: transparency={Transparency}, highContrast={HighContrast}, energySaver={EnergySaver}, intensity={Intensity:0.00} -> {Mode}.",
                transparency,
                highContrast,
                energySaver,
                next.Intensity,
                next.UseRefraction ? "glass" : "solid");
            PolicyChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (!_started)
        {
            return;
        }

        _uiSettings.AdvancedEffectsEnabledChanged -= OnSystemSignalChanged;
        _accessibility.HighContrastChanged -= OnSystemSignalChanged;
        try
        {
            PowerManager.EnergySaverStatusChanged -= OnEnergySaverChanged;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            // Already detached.
        }

        _preferences.Changed -= OnPreferencesChanged;
        _started = false;
    }

    private T SafeRead<T>(Func<T> read, T fallback)
    {
        try
        {
            return read();
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or TypeInitializationException)
        {
            _logger.LogDebug(ex, "A glass policy signal could not be read; using {Fallback}.", fallback);
            return fallback;
        }
    }

    private void OnSystemSignalChanged(UISettings sender, object args) => Refresh();

    private void OnSystemSignalChanged(AccessibilitySettings sender, object args) => Refresh();

    private void OnEnergySaverChanged(object? sender, object e) => Refresh();

    private void OnPreferencesChanged(object? sender, PreviewPreferences e) => Refresh();
}
