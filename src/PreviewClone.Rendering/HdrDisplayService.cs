using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Geometry;
using PreviewClone.Rendering.Internal;

namespace PreviewClone.Rendering;

/// <summary>
/// Describes the display a window is on for the Milestone 2 HDR focus gate (M2-DESIGN §5): enumerates every adapter's
/// <c>IDXGIOutput6</c> through <see cref="DxgiOutputLocator"/>, picks the output with the largest intersection with the
/// window rectangle (never <c>GetContainingOutput</c>), reads <c>DXGI_OUTPUT_DESC1</c> luminance and colour space (HDR =
/// <c>DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020</c>) and the SDR white level through
/// <c>DisplayConfigGetDeviceInfo(DISPLAYCONFIG_DEVICE_INFO_GET_SDR_WHITE_LEVEL)</c>, matched by GDI device name.
/// </summary>
/// <remarks>
/// Every failure degrades to safe values: no output → <see cref="HdrDisplayInfo.Sdr"/>; an unreadable SDR white level → 80
/// nits (scRGB reference white); implausible luminance metadata (0 or below SDR white on an HDR output) → a conservative
/// 1000-nit peak. The service never throws. Each <see cref="Query"/> enumerates afresh (call it on move and display change,
/// not per frame).
/// </remarks>
public sealed class HdrDisplayService : IHdrDisplayService
{
    /// <summary>The <c>SDRWhiteLevel</c> value that corresponds to 80 nits (the CCD API stores nits × 1000 / 80).</summary>
    public const double SdrWhiteLevelUnitsPer80Nits = 1000.0;

    /// <summary>The peak luminance assumed for an HDR output whose EDID reports no usable value.</summary>
    public const double FallbackHdrPeakNits = 1000.0;

    /// <summary>The highest SDR white level accepted from the CCD API (Windows' slider tops out at 480 nits).</summary>
    public const double MaxPlausibleSdrWhiteNits = 10000.0;

    private readonly DxgiOutputLocator _locator;
    private readonly Func<IReadOnlyDictionary<string, uint>> _sdrWhiteLevels;
    private readonly ILogger _logger;

    /// <summary>Creates the service.</summary>
    /// <param name="locator">The output locator, or <see langword="null"/> to create one.</param>
    /// <param name="logger">The logger.</param>
    public HdrDisplayService(DxgiOutputLocator? locator = null, ILogger<HdrDisplayService>? logger = null)
        : this(locator ?? new DxgiOutputLocator(), static () => DisplayConfigInterop.QuerySdrWhiteLevels(), logger)
    {
    }

    /// <summary>Creates the service with an injectable SDR white-level source (tests).</summary>
    internal HdrDisplayService(DxgiOutputLocator locator, Func<IReadOnlyDictionary<string, uint>> sdrWhiteLevels, ILogger<HdrDisplayService>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(locator);
        ArgumentNullException.ThrowIfNull(sdrWhiteLevels);
        _locator = locator;
        _sdrWhiteLevels = sdrWhiteLevels;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
    }

    /// <inheritdoc />
    /// <param name="windowRectPhysical">The window rectangle in virtual-desktop physical pixels (<c>GetWindowRect</c>).</param>
    public HdrDisplayInfo Query(RectD windowRectPhysical)
    {
        try
        {
            var outputs = _locator.EnumerateOutputs();
            var index = DxgiOutputLocator.SelectBestOutputIndex(outputs.Select(static o => o.DesktopBounds).ToArray(), ToPixelRect(windowRectPhysical));
            if (index < 0)
            {
                return HdrDisplayInfo.Sdr;
            }

            var output = outputs[index];
            uint? level = null;
            try
            {
                if (_sdrWhiteLevels().TryGetValue(output.DeviceName, out var raw))
                {
                    level = raw;
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Reading the SDR white level of {Device} failed; assuming 80 nits.", output.DeviceName);
            }

            return Compose(output, level);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Querying the display for HDR state failed; assuming SDR.");
            return HdrDisplayInfo.Sdr;
        }
    }

    /// <summary>Converts a raw CCD <c>SDRWhiteLevel</c> to nits (<c>level / 1000 × 80</c>); implausible values give 80 nits.</summary>
    /// <param name="sdrWhiteLevel">The raw level, or <see langword="null"/> when unknown.</param>
    /// <returns>The SDR white level in nits.</returns>
    public static double SdrWhiteLevelToNits(uint? sdrWhiteLevel)
    {
        if (sdrWhiteLevel is not { } level || level == 0)
        {
            return HdrDisplayInfo.ScRgbReferenceWhiteNits;
        }

        var nits = level / SdrWhiteLevelUnitsPer80Nits * HdrDisplayInfo.ScRgbReferenceWhiteNits;
        return nits is > 0 and <= MaxPlausibleSdrWhiteNits ? nits : HdrDisplayInfo.ScRgbReferenceWhiteNits;
    }

    /// <summary>Builds the display description for an output (pure).</summary>
    /// <param name="output">The selected output, or <see langword="null"/> when there is none.</param>
    /// <param name="sdrWhiteLevel">The raw CCD SDR white level of the output, or <see langword="null"/>.</param>
    /// <returns>The display description.</returns>
    public static HdrDisplayInfo Compose(DxgiOutputInfo? output, uint? sdrWhiteLevel)
    {
        if (output is null)
        {
            return HdrDisplayInfo.Sdr;
        }

        var hdr = output.IsHdrActive;
        var sdrWhite = hdr ? SdrWhiteLevelToNits(sdrWhiteLevel) : HdrDisplayInfo.ScRgbReferenceWhiteNits;
        var max = Sanitize(output.MaxLuminanceNits);
        var fullFrame = Sanitize(output.MaxFullFrameLuminanceNits);
        var min = Sanitize(output.MinLuminanceNits);
        if (hdr && max <= sdrWhite)
        {
            // No usable EDID peak: a conservative HDR10 mastering peak (still at least SDR white).
            max = Math.Max(FallbackHdrPeakNits, sdrWhite);
        }

        if (!hdr && max <= 0)
        {
            max = HdrDisplayInfo.ScRgbReferenceWhiteNits;
        }

        if (fullFrame <= 0 || fullFrame > max)
        {
            fullFrame = max;
        }

        return new HdrDisplayInfo(hdr, sdrWhite, max, fullFrame, Math.Min(min, max), output.DeviceName);
    }

    private static double Sanitize(float nits) => float.IsFinite(nits) && nits > 0 ? nits : 0;

    private static PixelRect ToPixelRect(RectD rect)
    {
        if (!double.IsFinite(rect.X) || !double.IsFinite(rect.Y) || !double.IsFinite(rect.Width) || !double.IsFinite(rect.Height))
        {
            return new PixelRect(0, 0, 0, 0);
        }

        var left = (int)Math.Floor(rect.X);
        var top = (int)Math.Floor(rect.Y);
        var right = (int)Math.Ceiling(rect.X + Math.Max(0, rect.Width));
        var bottom = (int)Math.Ceiling(rect.Y + Math.Max(0, rect.Height));
        return new PixelRect(left, top, right - left, bottom - top);
    }
}
