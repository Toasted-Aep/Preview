using PreviewClone.Core.Abstractions.Export;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;
using PreviewClone.Export.Internal;

namespace PreviewClone.Export;

/// <summary>
/// Decides how Save and Export write an image's HDR content (M2-DESIGN §5). The rules, in order:
/// <list type="number">
/// <item><description>No gain map, no <see cref="ImageDocState.IsHdrContent"/> and no float frame: <see cref="ExportHdrSupport.NotApplicable"/>.</description></item>
/// <item><description>JPEG target and a usable gain map (see <see cref="IsGainMapUsable"/>): <see cref="ExportHdrSupport.GainMap"/>. The SDR
/// base is written (adjustments baked at headroom 1) and the gain map rides along through
/// <see cref="ImageEncodeOptions.GainMap"/>.</description></item>
/// <item><description>A target that stores float samples (<see cref="CanStoreFloat"/>): <see cref="ExportHdrSupport.FloatPixels"/>. A gain map is
/// applied at its full <see cref="GainMapMetadata.PeakHeadroom"/> before the adjustments.</description></item>
/// <item><description>Anything else: <see cref="ExportHdrSupport.SdrOnly"/> (the SDR base, or float pixels clipped by the encoder).</description></item>
/// </list>
/// </summary>
/// <remarks>
/// <para><b>Edited gain-map images keep their map</b> unless the edit makes it invalid. Geometry edits (rotate,
/// flip, crop, frame deletion) are kept aligned by the imaging commands, which transform the map and drop its
/// <see cref="GainMapImage.EncodedMap"/> so the encoder re-encodes the transformed map; only an untouched map is re-muxed
/// byte for byte. Adjust Color edits are applied to the SDR base only and the map is kept: a gain map stores the HDR/SDR
/// ratio in linear light, so multiplicative edits (exposure, white balance) carry over to the HDR rendition exactly and
/// tonal edits approximately. Burned-in markup is an SDR colour: the written map is made neutral under it
/// (<see cref="GainMapMarkup"/>) and re-encoded, the map of the open document stays as it is. A map whose aspect ratio no longer matches the first frame is
/// treated as invalid and dropped (<see cref="IsGainMapUsable"/>), as is a map whose frame is not written.</para>
/// </remarks>
public static class HdrExportPolicy
{
    /// <summary>Returns whether the image has HDR content: a gain map, an HDR flag or float frames.</summary>
    /// <param name="image">The image payload.</param>
    /// <returns><see langword="true"/> when the image has content above SDR white.</returns>
    public static bool HasHdrContent(ImageDocState image)
    {
        ArgumentNullException.ThrowIfNull(image);
        return image.GainMap is not null || image.IsHdrContent || image.Frames.Any(f => f.Format.IsFloatingPoint());
    }

    /// <summary>
    /// Returns whether the image's gain map still fits its first frame: the map exists, the image has frames and the
    /// map's aspect ratio matches the first frame's within one map texel (maps are usually stored at reduced size).
    /// </summary>
    /// <param name="image">The image payload.</param>
    /// <returns><see langword="true"/> when the gain map can be written or baked.</returns>
    public static bool IsGainMapUsable(ImageDocState image)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (image.GainMap is not { } gainMap || image.Frames.Count == 0)
        {
            return false;
        }

        var frame = image.Frames[0];
        var map = gainMap.Map;
        if (frame.Width <= 0 || frame.Height <= 0 || map.Width <= 0 || map.Height <= 0)
        {
            return false;
        }

        var frameAspect = (double)frame.Width / frame.Height;
        var mapAspect = (double)map.Width / map.Height;
        var tolerance = (1.0 / Math.Min(map.Width, map.Height)) + 1e-3;
        return Math.Abs(mapAspect - frameAspect) / frameAspect <= tolerance;
    }

    /// <summary>Returns whether <paramref name="format"/> written at <paramref name="bitDepth"/> bits per channel keeps float samples.</summary>
    /// <param name="format">The target format.</param>
    /// <param name="bitDepth">The resolved bits per channel.</param>
    /// <returns><see langword="true"/> for OpenEXR and Radiance HDR, and for HDR-capable formats at 16 bits or more.</returns>
    public static bool CanStoreFloat(ImageFormatDescriptor format, int bitDepth)
    {
        ArgumentNullException.ThrowIfNull(format);
        return format.SupportsHdr
            && (format.Id is WellKnownFormatIds.OpenExr or WellKnownFormatIds.RadianceHdr || bitDepth >= 16);
    }

    /// <summary>Resolves how <paramref name="format"/> keeps the HDR content of <paramref name="image"/>.</summary>
    /// <param name="image">The image payload.</param>
    /// <param name="format">The target format.</param>
    /// <param name="bitDepth">
    /// The bits per channel the user asked for (Export), or <see langword="null"/> for Save, which picks the deepest
    /// float-capable depth the format supports.
    /// </param>
    /// <returns>The support level.</returns>
    public static ExportHdrSupport Resolve(ImageDocState image, ImageFormatDescriptor format, int? bitDepth = null)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(format);
        if (!HasHdrContent(image))
        {
            return ExportHdrSupport.NotApplicable;
        }

        if (format.Id == WellKnownFormatIds.Jpeg && IsGainMapUsable(image))
        {
            return ExportHdrSupport.GainMap;
        }

        var depth = ImagePixels.ResolveBitDepth(format.BitDepths, bitDepth ?? 16);
        return CanStoreFloat(format, depth) ? ExportHdrSupport.FloatPixels : ExportHdrSupport.SdrOnly;
    }

    /// <summary>
    /// Returns the linear headroom a gain map is baked at for a float target: <c>2^HdrCapacityMax</c> (≥ 1), where the
    /// weight of an SDR-base map is 1 (full HDR rendition) and that of an HDR-base map is 0 (the HDR base itself).
    /// </summary>
    /// <param name="gainMap">The gain map.</param>
    /// <returns>The headroom.</returns>
    public static double BakeHeadroom(GainMapImage gainMap)
    {
        ArgumentNullException.ThrowIfNull(gainMap);
        var headroom = gainMap.Metadata.HdrCapacityMaxLinear;
        return double.IsFinite(headroom) ? Math.Max(1.0, headroom) : 1.0;
    }
}
