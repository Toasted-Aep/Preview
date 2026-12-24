using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Abstractions.Rendering;

/// <summary>
/// HDR telemetry of the display a window is on (DXGI <c>DXGI_OUTPUT_DESC1</c> plus the Windows SDR white level).
/// </summary>
/// <param name="IsHdrActive">Whether the output is in HDR mode (<c>RGB_FULL_G2084_NONE_P2020</c>).</param>
/// <param name="SdrWhiteNits">The SDR reference white level in nits (&gt; 0; 80 is the scRGB reference).</param>
/// <param name="MaxLuminanceNits">The peak luminance in nits.</param>
/// <param name="MaxFullFrameNits">The full-frame peak luminance in nits.</param>
/// <param name="MinLuminanceNits">The minimum luminance in nits.</param>
/// <param name="DeviceName">The output device name (e.g. <c>\\.\DISPLAY1</c>).</param>
public sealed record HdrDisplayInfo(bool IsHdrActive, double SdrWhiteNits, double MaxLuminanceNits, double MaxFullFrameNits, double MinLuminanceNits, string DeviceName)
{
    /// <summary>The scRGB reference white in nits (scRGB 1.0).</summary>
    public const double ScRgbReferenceWhiteNits = 80.0;

    /// <summary>Gets an SDR display with no telemetry (80-nit white, headroom 1).</summary>
    public static HdrDisplayInfo Sdr { get; } = new(false, ScRgbReferenceWhiteNits, ScRgbReferenceWhiteNits, ScRgbReferenceWhiteNits, 0, string.Empty);

    /// <summary>Gets the SDR white level in nits.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive and finite.</exception>
    public double SdrWhiteNits { get; init; } = SdrWhiteNits > 0 && double.IsFinite(SdrWhiteNits)
        ? SdrWhiteNits
        : throw new ArgumentOutOfRangeException(nameof(SdrWhiteNits), SdrWhiteNits, "SDR white must be positive and finite.");

    /// <summary>Gets the peak luminance in nits.</summary>
    public double MaxLuminanceNits { get; init; } = RequireNits(MaxLuminanceNits, nameof(MaxLuminanceNits));

    /// <summary>Gets the full-frame peak luminance in nits.</summary>
    public double MaxFullFrameNits { get; init; } = RequireNits(MaxFullFrameNits, nameof(MaxFullFrameNits));

    /// <summary>Gets the minimum luminance in nits.</summary>
    public double MinLuminanceNits { get; init; } = RequireNits(MinLuminanceNits, nameof(MinLuminanceNits));

    /// <summary>Gets the device name.</summary>
    public string DeviceName { get; init; } = DeviceName ?? string.Empty;

    /// <summary>Gets the maximum headroom: <c>max(1, MaxLuminanceNits / SdrWhiteNits)</c> while HDR is active, otherwise 1.</summary>
    public double MaxHeadroom => IsHdrActive ? Math.Max(1.0, MaxLuminanceNits / SdrWhiteNits) : 1.0;

    private static double RequireNits(double value, string name)
        => value >= 0 && double.IsFinite(value) ? value : throw new ArgumentOutOfRangeException(name, value, "Luminance must be finite and non-negative.");
}

/// <summary>Queries HDR telemetry for the display a window is on (implemented in Rendering).</summary>
public interface IHdrDisplayService
{
    /// <summary>
    /// Returns the telemetry of the output with the largest intersection with <paramref name="windowRectPhysical"/>
    /// (never <c>GetContainingOutput</c>); <see cref="HdrDisplayInfo.Sdr"/> when nothing intersects.
    /// </summary>
    /// <param name="windowRectPhysical">The window rectangle in physical desktop pixels (<c>GetWindowRect</c>).</param>
    /// <returns>The telemetry.</returns>
    HdrDisplayInfo Query(RectD windowRectPhysical);
}

/// <summary>The HDR presentation parameters the renderer uses for the next frames.</summary>
/// <param name="Headroom">The current linear headroom (≥ 1; 1 reproduces SDR exactly).</param>
/// <param name="SdrWhiteNits">The SDR white level in nits (content 1.0 is presented at <c>SdrWhiteNits / 80</c> scRGB).</param>
/// <param name="IsHdrDisplay">Whether the display is in HDR mode.</param>
public sealed record HdrPresentationState(double Headroom, double SdrWhiteNits, bool IsHdrDisplay)
{
    /// <summary>Gets the SDR state (headroom 1, 80-nit white, SDR display).</summary>
    public static HdrPresentationState Sdr { get; } = new(1.0, HdrDisplayInfo.ScRgbReferenceWhiteNits, false);

    /// <summary>Gets the current headroom.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is below 1 or not finite.</exception>
    public double Headroom { get; init; } = Headroom >= 1.0 && double.IsFinite(Headroom)
        ? Headroom
        : throw new ArgumentOutOfRangeException(nameof(Headroom), Headroom, "Headroom must be finite and at least 1.");

    /// <summary>Gets the SDR white level in nits.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive and finite.</exception>
    public double SdrWhiteNits { get; init; } = SdrWhiteNits > 0 && double.IsFinite(SdrWhiteNits)
        ? SdrWhiteNits
        : throw new ArgumentOutOfRangeException(nameof(SdrWhiteNits), SdrWhiteNits, "SDR white must be positive and finite.");

    /// <summary>Gets the scRGB value SDR white is presented at (<c>SdrWhiteNits / 80</c>).</summary>
    public double ScRgbSdrWhite => SdrWhiteNits / HdrDisplayInfo.ScRgbReferenceWhiteNits;
}
