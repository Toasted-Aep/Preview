using System.Runtime.InteropServices;
using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Color;

/// <summary>
/// The reference gain-map application (ISO 21496-1 / Ultra HDR v1), mirrored by the renderer's tile shader:
/// <list type="number">
/// <item>weight <c>w = clamp((log2 H − HdrCapacityMin) / (HdrCapacityMax − HdrCapacityMin), 0, 1)</c> for display headroom
/// <c>H</c> (capacities are log2; this equals <c>(log2 H − log2 Cmin) / (log2 Cmax − log2 Cmin)</c> for linear capacities);
/// <c>w = 1 − w</c> when the base rendition is HDR; when both capacities are equal, <c>w</c> steps from 0 to 1 at that
/// headroom;</item>
/// <item>recovery <c>r = clamp(g, 0, 1)^(1/Gamma)</c> for the map value <c>g</c>;</item>
/// <item>log boost <c>b = GainMapMin·(1 − r) + GainMapMax·r</c> (log2 domain interpolation);</item>
/// <item>output <c>(base + offsetBase)·2^(b·w) − offsetAlternate</c>, where for an SDR base offsetBase = OffsetSdr and
/// offsetAlternate = OffsetHdr (swapped for an HDR base).</item>
/// </list>
/// With equal offsets and <c>w = 0</c> the base is returned exactly.
/// </summary>
public static class GainMapMath
{
    /// <summary>Computes the map weight for a display headroom.</summary>
    /// <param name="displayHeadroom">The current linear display headroom (1 = SDR; values below 1 count as 1).</param>
    /// <param name="metadata">The metadata.</param>
    /// <returns>The weight in [0, 1].</returns>
    public static double Weight(double displayHeadroom, GainMapMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        var h = double.IsNaN(displayHeadroom) ? 1.0 : Math.Max(1.0, displayHeadroom);
        var logH = Math.Log2(h);
        double w;
        var span = metadata.HdrCapacityMax - metadata.HdrCapacityMin;
        if (span <= 0)
        {
            w = logH >= metadata.HdrCapacityMax ? 1.0 : 0.0;
        }
        else
        {
            w = Math.Clamp((logH - metadata.HdrCapacityMin) / span, 0.0, 1.0);
        }

        return metadata.BaseRenditionIsHdr ? 1.0 - w : w;
    }

    /// <summary>Returns the log2 boost for one channel's map value (before weighting).</summary>
    /// <param name="gain">The map value in [0, 1] (clamped).</param>
    /// <param name="channel">The channel parameters.</param>
    /// <returns>The log2 boost.</returns>
    public static double LogBoost(double gain, GainMapChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        var g = double.IsNaN(gain) ? 0 : Math.Clamp(gain, 0.0, 1.0);
        var recovery = channel.Gamma == 1.0 ? g : Math.Pow(g, 1.0 / channel.Gamma);
        return (channel.GainMapMin * (1.0 - recovery)) + (channel.GainMapMax * recovery);
    }

    /// <summary>Applies the map to one linear channel value.</summary>
    /// <param name="linearBase">The base rendition's linear value.</param>
    /// <param name="gain">The map value in [0, 1].</param>
    /// <param name="weight">The weight from <see cref="Weight"/>.</param>
    /// <param name="channel">The channel parameters.</param>
    /// <param name="baseRenditionIsHdr">Whether the base rendition is HDR (swaps the offsets).</param>
    /// <returns>The output linear value (unbounded).</returns>
    public static double Apply(double linearBase, double gain, double weight, GainMapChannel channel, bool baseRenditionIsHdr = false)
    {
        var boost = Math.Pow(2.0, LogBoost(gain, channel) * weight);
        var offsetBase = baseRenditionIsHdr ? channel.OffsetHdr : channel.OffsetSdr;
        var offsetAlternate = baseRenditionIsHdr ? channel.OffsetSdr : channel.OffsetHdr;
        return ((linearBase + offsetBase) * boost) - offsetAlternate;
    }

    /// <summary>Applies the map to a linear colour.</summary>
    /// <param name="linearBase">The base rendition's linear colour (straight alpha).</param>
    /// <param name="gain">The map sample per channel (R, G, B in [0, 1]; equal components for single-channel maps).</param>
    /// <param name="weight">The weight from <see cref="Weight"/>.</param>
    /// <param name="metadata">The metadata.</param>
    /// <returns>The output linear colour (unbounded).</returns>
    public static LinearRgb Apply(LinearRgb linearBase, LinearRgb gain, double weight, GainMapMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        if (weight == 0 && metadata.Red.OffsetSdr == metadata.Red.OffsetHdr && metadata.Green.OffsetSdr == metadata.Green.OffsetHdr
            && metadata.Blue.OffsetSdr == metadata.Blue.OffsetHdr)
        {
            return linearBase;
        }

        var hdrBase = metadata.BaseRenditionIsHdr;
        return new LinearRgb(
            Apply(linearBase.R, gain.R, weight, metadata.Red, hdrBase),
            Apply(linearBase.G, gain.G, weight, metadata.Green, hdrBase),
            Apply(linearBase.B, gain.B, weight, metadata.Blue, hdrBase));
    }

    /// <summary>
    /// Samples a map bilinearly (edge-clamped) at the position matching base pixel (<paramref name="x"/>, <paramref name="y"/>)
    /// of a <paramref name="baseWidth"/> × <paramref name="baseHeight"/> image: map coordinates
    /// <c>u = (x + 0.5)·mapWidth/baseWidth − 0.5</c> (same for v).
    /// </summary>
    /// <param name="map">The map buffer.</param>
    /// <param name="x">The base pixel column.</param>
    /// <param name="y">The base pixel row.</param>
    /// <param name="baseWidth">The base image width.</param>
    /// <param name="baseHeight">The base image height.</param>
    /// <returns>The normalised map value per channel.</returns>
    public static LinearRgb Sample(ImageFrameBuffer map, int x, int y, int baseWidth, int baseHeight)
    {
        ArgumentNullException.ThrowIfNull(map);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(baseWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(baseHeight);
        var u = ((x + 0.5) * map.Width / baseWidth) - 0.5;
        var v = ((y + 0.5) * map.Height / baseHeight) - 0.5;
        var x0 = (int)Math.Floor(u);
        var y0 = (int)Math.Floor(v);
        var fx = u - x0;
        var fy = v - y0;
        var c00 = Texel(map, x0, y0);
        var c10 = Texel(map, x0 + 1, y0);
        var c01 = Texel(map, x0, y0 + 1);
        var c11 = Texel(map, x0 + 1, y0 + 1);
        return LinearRgb.Lerp(LinearRgb.Lerp(c00, c10, fx), LinearRgb.Lerp(c01, c11, fx), fy);
    }

    /// <summary>Reads one map texel (edge-clamped) as normalised per-channel values.</summary>
    /// <param name="map">The map buffer.</param>
    /// <param name="x">The column (clamped).</param>
    /// <param name="y">The row (clamped).</param>
    /// <returns>The normalised value per channel.</returns>
    public static LinearRgb Texel(ImageFrameBuffer map, int x, int y)
    {
        ArgumentNullException.ThrowIfNull(map);
        x = Math.Clamp(x, 0, map.Width - 1);
        y = Math.Clamp(y, 0, map.Height - 1);
        var px = map.GetPixel(x, y);
        switch (map.Format)
        {
            case PixelFormatKind.Gray8:
                var g = px[0] / 255.0;
                return new LinearRgb(g, g, g);
            case PixelFormatKind.Bgra8Premultiplied:
            case PixelFormatKind.Bgra8Straight:
                return new LinearRgb(px[2] / 255.0, px[1] / 255.0, px[0] / 255.0);
            case PixelFormatKind.Rgba16Float:
                var h = MemoryMarshal.Cast<byte, Half>(px);
                return new LinearRgb((double)h[0], (double)h[1], (double)h[2]);
            case PixelFormatKind.Rgba32Float:
                var f = MemoryMarshal.Cast<byte, float>(px);
                return new LinearRgb(f[0], f[1], f[2]);
            default:
                throw new NotSupportedException($"Pixel format {map.Format} is not supported for gain maps.");
        }
    }
}
