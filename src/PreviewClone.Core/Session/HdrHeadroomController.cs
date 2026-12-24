using PreviewClone.Core.Abstractions.Rendering;

namespace PreviewClone.Core.Session;

/// <summary>
/// The foreground-gated HDR headroom state machine (M2-DESIGN §1 and §5). It ramps <see cref="Current"/> over
/// <see cref="RampDuration"/> with smoothstep easing toward <see cref="Target"/> =
/// <c>min(ContentPeakHeadroom, DisplayMaxHeadroom)</c> while the window is foreground and key and the content is HDR, and
/// toward 1.0 otherwise. Changing an input mid-ramp starts a new ramp from the current value, so the headroom never jumps.
/// </summary>
/// <remarks>
/// Pure and clock-driven: time comes from the injected <see cref="TimeProvider"/> (<see cref="TimeProvider.GetTimestamp"/>).
/// The host calls <see cref="Tick"/> each frame while <see cref="IsRamping"/> is true. Not thread-safe: use it from one
/// thread (the UI thread).
/// </remarks>
public sealed class HdrHeadroomController
{
    private const double Epsilon = 1e-9;
    private readonly TimeProvider _time;
    private bool _isForeground;
    private bool _isKeyWindow;
    private double _contentPeak = 1.0;
    private double _displayMax = 1.0;
    private double _rampFrom = 1.0;
    private double _rampTo = 1.0;
    private long _rampStart;

    /// <summary>Initializes a controller at headroom 1.0 (background, SDR content, SDR display).</summary>
    /// <param name="timeProvider">The clock; <see cref="TimeProvider.System"/> when <see langword="null"/>.</param>
    public HdrHeadroomController(TimeProvider? timeProvider = null)
    {
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Raised when <see cref="Current"/> or <see cref="IsRamping"/> changes.</summary>
    public event EventHandler? Changed;

    /// <summary>Gets the ramp duration (200 ms).</summary>
    public static TimeSpan RampDuration { get; } = TimeSpan.FromMilliseconds(200);

    /// <summary>Gets a value indicating whether the window is the foreground (active) window.</summary>
    public bool IsForeground => _isForeground;

    /// <summary>Gets a value indicating whether the window is the key (input-focus) window.</summary>
    public bool IsKeyWindow => _isKeyWindow;

    /// <summary>Gets the content's peak headroom (1 = SDR content).</summary>
    public double ContentPeakHeadroom => _contentPeak;

    /// <summary>Gets the display's maximum headroom (1 = SDR display).</summary>
    public double DisplayMaxHeadroom => _displayMax;

    /// <summary>Gets a value indicating whether the content is HDR (peak headroom above 1).</summary>
    public bool IsContentHdr => _contentPeak > 1.0 + Epsilon;

    /// <summary>Gets the headroom the controller is heading to.</summary>
    public double Target => _isForeground && _isKeyWindow && IsContentHdr ? Math.Max(1.0, Math.Min(_contentPeak, _displayMax)) : 1.0;

    /// <summary>Gets the current headroom (updated by <see cref="Tick"/> and by input changes).</summary>
    public double Current { get; private set; } = 1.0;

    /// <summary>Gets a value indicating whether a ramp is in progress.</summary>
    public bool IsRamping { get; private set; }

    /// <summary>Sets the window activation flags (WM_ACTIVATE / WM_ACTIVATEAPP).</summary>
    /// <param name="isForeground">Whether the window is foreground.</param>
    /// <param name="isKeyWindow">Whether the window is key.</param>
    public void SetWindowState(bool isForeground, bool isKeyWindow)
    {
        _isForeground = isForeground;
        _isKeyWindow = isKeyWindow;
        Retarget();
    }

    /// <summary>Sets the content's peak headroom (1 for SDR content).</summary>
    /// <param name="peakHeadroom">The peak headroom (≥ 1).</param>
    /// <exception cref="ArgumentOutOfRangeException">The value is below 1 or not finite.</exception>
    public void SetContentPeakHeadroom(double peakHeadroom)
    {
        _contentPeak = RequireHeadroom(peakHeadroom, nameof(peakHeadroom));
        Retarget();
    }

    /// <summary>Sets the display's maximum headroom (after a move or display change).</summary>
    /// <param name="maxHeadroom">The display maximum (≥ 1).</param>
    /// <exception cref="ArgumentOutOfRangeException">The value is below 1 or not finite.</exception>
    public void SetDisplayMaxHeadroom(double maxHeadroom)
    {
        _displayMax = RequireHeadroom(maxHeadroom, nameof(maxHeadroom));
        Retarget();
    }

    /// <summary>Advances the ramp to the current time; raises <see cref="Changed"/> when the state changed.</summary>
    public void Tick()
    {
        var before = (Current, IsRamping);
        Advance();
        RaiseIfChanged(before);
    }

    /// <summary>Builds the renderer state for the current headroom on a display.</summary>
    /// <param name="display">The display telemetry.</param>
    /// <returns>The presentation state.</returns>
    public HdrPresentationState ToPresentationState(HdrDisplayInfo display)
    {
        ArgumentNullException.ThrowIfNull(display);
        return new HdrPresentationState(Current, display.SdrWhiteNits, display.IsHdrActive);
    }

    private void Retarget()
    {
        var before = (Current, IsRamping);
        Advance();
        var target = Target;
        if (Math.Abs(target - _rampTo) > Epsilon || (!IsRamping && Math.Abs(Current - target) > Epsilon))
        {
            _rampFrom = Current;
            _rampTo = target;
            _rampStart = _time.GetTimestamp();
            IsRamping = Math.Abs(_rampFrom - _rampTo) > Epsilon;
            if (!IsRamping)
            {
                Current = target;
            }
        }

        RaiseIfChanged(before);
    }

    private void Advance()
    {
        if (!IsRamping)
        {
            return;
        }

        var t = _time.GetElapsedTime(_rampStart).TotalMilliseconds / RampDuration.TotalMilliseconds;
        if (t >= 1.0)
        {
            Current = _rampTo;
            IsRamping = false;
            return;
        }

        t = Math.Max(0.0, t);
        var eased = t * t * (3.0 - (2.0 * t));
        Current = _rampFrom + ((_rampTo - _rampFrom) * eased);
    }

    private void RaiseIfChanged((double Current, bool IsRamping) before)
    {
        if (before.Current != Current || before.IsRamping != IsRamping)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private static double RequireHeadroom(double value, string name)
        => value >= 1.0 && double.IsFinite(value)
            ? value
            : throw new ArgumentOutOfRangeException(name, value, "Headroom must be finite and at least 1.");
}
