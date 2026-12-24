using PreviewClone.Core.Geometry;

namespace PreviewClone.Rendering;

/// <summary>The colour space a display output currently scans out (subset of <c>DXGI_COLOR_SPACE_TYPE</c>).</summary>
public enum DisplayColorSpace
{
    /// <summary>A colour space not listed below (see <see cref="DxgiOutputInfo.RawColorSpace"/>).</summary>
    Other = -1,

    /// <summary><c>DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709</c>: SDR sRGB.</summary>
    SrgbG22P709 = 0,

    /// <summary><c>DXGI_COLOR_SPACE_RGB_FULL_G10_NONE_P709</c>: linear scRGB.</summary>
    ScRgbG10P709 = 1,

    /// <summary><c>DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020</c>: HDR10 (Windows HDR enabled).</summary>
    Hdr10G2084P2020 = 12,
}

/// <summary>One display output as reported by <c>IDXGIOutput6::GetDesc1</c>.</summary>
/// <param name="DeviceName">The GDI device name (e.g. <c>\\.\DISPLAY1</c>).</param>
/// <param name="AdapterDescription">The description of the adapter the output is attached to.</param>
/// <param name="DesktopBounds">The output's rectangle in virtual-desktop pixels (may have negative coordinates).</param>
/// <param name="MonitorHandle">The <c>HMONITOR</c>.</param>
/// <param name="ColorSpace">The current colour space.</param>
/// <param name="RawColorSpace">The raw <c>DXGI_COLOR_SPACE_TYPE</c> value.</param>
/// <param name="BitsPerColor">The scan-out bits per colour channel.</param>
/// <param name="MinLuminanceNits">The minimum luminance in nits.</param>
/// <param name="MaxLuminanceNits">The peak luminance in nits.</param>
/// <param name="MaxFullFrameLuminanceNits">The maximum full-frame luminance in nits.</param>
public sealed record DxgiOutputInfo(
    string DeviceName,
    string AdapterDescription,
    PixelRect DesktopBounds,
    nint MonitorHandle,
    DisplayColorSpace ColorSpace,
    int RawColorSpace,
    int BitsPerColor,
    float MinLuminanceNits,
    float MaxLuminanceNits,
    float MaxFullFrameLuminanceNits)
{
    /// <summary>The reference SDR white level (scRGB 1.0) in nits.</summary>
    public const float SdrReferenceWhiteNits = 80f;

    /// <summary>Gets a value indicating whether Windows HDR is enabled on the output (HDR10 scan-out).</summary>
    public bool IsHdrActive => ColorSpace == DisplayColorSpace.Hdr10G2084P2020;

    /// <summary>
    /// Gets the peak luminance relative to scRGB reference white (<see cref="MaxLuminanceNits"/> / 80, at least 1); the
    /// Milestone 2 HDR gate ramps the canvas headroom towards this value.
    /// </summary>
    public float MaxHeadroom => MaxLuminanceNits > SdrReferenceWhiteNits ? MaxLuminanceNits / SdrReferenceWhiteNits : 1f;
}
