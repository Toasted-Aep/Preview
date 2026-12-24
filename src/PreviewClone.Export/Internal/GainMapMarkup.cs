using PreviewClone.Core.Abstractions.Overlay;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;

namespace PreviewClone.Export.Internal;

/// <summary>
/// Makes a gain map neutral where markup covers the picture. A gain map belongs to the photo: left alone, it would brighten a
/// red arrow drawn over a bright sky far above SDR white on an HDR display. Under opaque markup the log2 boost becomes 0, so the
/// markup shows at its SDR colour at every display headroom; under translucent markup the boost is scaled by the part of the
/// picture that still shows, <c>boost · (1 − coverage)</c>. Texels that no covered pixel samples keep their exact value.
/// </summary>
/// <remarks>
/// A map is usually smaller than its image and is sampled bilinearly, so a texel takes the largest coverage of all the pixels
/// that read it. Averaging instead would leave a glow on thin strokes and along every edge.
/// </remarks>
internal static class GainMapMarkup
{
    private const double SampleTolerance = 1e-6;

    /// <summary>
    /// Starts rasterizing the markup of a frame on its own, as a transparent layer of the frame's size. The overlay is read
    /// before the method returns.
    /// </summary>
    /// <param name="rasterizer">The host's rasterizer, or <see langword="null"/>.</param>
    /// <param name="document">The image document.</param>
    /// <param name="frameIndex">The overlay page index.</param>
    /// <param name="frame">The frame whose size the layer takes.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The layer, or <see langword="null"/> when the frame has no markup.</returns>
    public static async Task<ImageFrameBuffer?> RasterizeCoverageAsync(IOverlayRasterizer? rasterizer, PreviewDocument document, int frameIndex, ImageFrameBuffer frame, CancellationToken ct)
    {
        if (rasterizer is null || !rasterizer.HasMarkup(document, frameIndex))
        {
            return null;
        }

        var layer = ImageFrameBuffer.Create(frame.Width, frame.Height, PixelFormatKind.Bgra8Premultiplied, frame.DpiX, frame.DpiY);
        var drawn = await rasterizer.RasterizeAsync(document, frameIndex, layer, ct).ConfigureAwait(false);
        return ReferenceEquals(drawn, layer) ? null : drawn;
    }

    /// <summary>Returns the gain map with a neutral boost under the markup.</summary>
    /// <param name="gainMap">The gain map of the frame; it is not modified.</param>
    /// <param name="markup">The markup layer (BGRA8), at the size of the frame.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>
    /// A map without <see cref="GainMapImage.EncodedMap"/>, so that the encoder writes the new pixels, or
    /// <paramref name="gainMap"/> itself (which is copied byte for byte) when the markup covers nothing or the map is neutral.
    /// </returns>
    public static GainMapImage Neutralise(GainMapImage gainMap, ImageFrameBuffer markup, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(gainMap);
        ArgumentNullException.ThrowIfNull(markup);
        var map = gainMap.Map;
        if (Coverage(markup, map.Width, map.Height, ct) is not { } coverage)
        {
            return gainMap;
        }

        var before = gainMap.Metadata;
        var after = new GainMapMetadata(
            WithNeutral(before.Red), WithNeutral(before.Green), WithNeutral(before.Blue),
            before.HdrCapacityMin, before.HdrCapacityMax, before.BaseRenditionIsHdr);

        // One gray value is neutral for all channels only when they share their parameters.
        var gray = map.Format == PixelFormatKind.Gray8 && before.IsSingleChannel;
        var tables = new Table[3];
        for (var channel = 0; channel < 3; channel++)
        {
            tables[channel] = channel > 0 && before.IsSingleChannel ? tables[0] : new Table(before.GetChannel(channel), after.GetChannel(channel));
        }

        var isChanged = !after.Equals(before);
        var output = ImageFrameBuffer.Create(map.Width, map.Height, gray ? PixelFormatKind.Gray8 : PixelFormatKind.Bgra8Straight);
        for (var y = 0; y < map.Height; y++)
        {
            ct.ThrowIfCancellationRequested();
            var row = output.GetRow(y);
            for (var x = 0; x < map.Width; x++)
            {
                var covered = coverage[((long)y * map.Width) + x];
                var texel = GainMapMath.Texel(map, x, y);
                var red = tables[0].Encode(texel.R, covered);
                isChanged |= red != Code(texel.R);
                if (gray)
                {
                    row[x] = red;
                    continue;
                }

                var green = tables[1].Encode(texel.G, covered);
                var blue = tables[2].Encode(texel.B, covered);
                isChanged |= green != Code(texel.G) || blue != Code(texel.B);
                (row[x * 4], row[(x * 4) + 1], row[(x * 4) + 2], row[(x * 4) + 3]) = (blue, green, red, 255);
            }
        }

        if (!isChanged)
        {
            return gainMap;
        }

        return new GainMapImage(output, after, EncodedMap: null, after.Equals(before) ? gainMap.EncodedMetadata : null);
    }

    /// <summary>
    /// Returns, for every map texel, the largest markup alpha among the pixels whose bilinear sample reads it
    /// (<see cref="GainMapMath.Sample"/>), or <see langword="null"/> when the layer is transparent.
    /// </summary>
    private static byte[]? Coverage(ImageFrameBuffer markup, int mapWidth, int mapHeight, CancellationToken ct)
    {
        var columns = Samples(markup.Width, mapWidth);
        var coverage = new byte[(long)mapWidth * mapHeight];
        var line = new byte[mapWidth];
        var isCovered = false;
        for (var y = 0; y < markup.Height; y++)
        {
            ct.ThrowIfCancellationRequested();
            var row = markup.GetRowReadOnly(y)[..(markup.Width * 4)];
            var start = row.IndexOfAnyExcept((byte)0);
            if (start < 0)
            {
                continue;
            }

            Array.Clear(line);
            var isRowCovered = false;
            for (var x = start / 4; x < markup.Width; x++)
            {
                var alpha = row[(x * 4) + 3];
                if (alpha == 0)
                {
                    continue;
                }

                isRowCovered = true;
                var (first, last) = columns[x];
                for (var t = first; t <= last; t++)
                {
                    line[t] = Math.Max(line[t], alpha);
                }
            }

            if (!isRowCovered)
            {
                continue;
            }

            isCovered = true;
            var (top, bottom) = Sample(y, markup.Height, mapHeight);
            for (var t = top; t <= bottom; t++)
            {
                var target = coverage.AsSpan(t * mapWidth, mapWidth);
                for (var x = 0; x < mapWidth; x++)
                {
                    target[x] = Math.Max(target[x], line[x]);
                }
            }
        }

        return isCovered ? coverage : null;
    }

    private static (int First, int Last)[] Samples(int size, int mapSize)
    {
        var result = new (int First, int Last)[size];
        for (var i = 0; i < size; i++)
        {
            result[i] = Sample(i, size, mapSize);
        }

        return result;
    }

    /// <summary>Returns the texels that pixel <paramref name="i"/> reads or lies on, along one axis.</summary>
    private static (int First, int Last) Sample(int i, int size, int mapSize)
    {
        var scale = (double)mapSize / size;
        var centre = ((i + 0.5) * scale) - 0.5;
        var first = Math.Min(Math.Floor(centre + SampleTolerance), Math.Floor((i * scale) + SampleTolerance));
        var last = Math.Max(Math.Ceiling(centre - SampleTolerance), Math.Ceiling(((i + 1) * scale) - SampleTolerance) - 1);
        return ((int)Math.Clamp(first, 0, mapSize - 1), (int)Math.Clamp(last, 0, mapSize - 1));
    }

    /// <summary>Widens a channel's range to include a boost of 1 (log2 0), which some maps cannot express.</summary>
    private static GainMapChannel WithNeutral(GainMapChannel channel)
        => channel.GainMapMin <= 0 && channel.GainMapMax >= 0
            ? channel
            : new GainMapChannel(Math.Min(0, channel.GainMapMin), Math.Max(0, channel.GainMapMax), channel.Gamma, channel.OffsetSdr, channel.OffsetHdr);

    private static byte Code(double value) => (byte)Math.Round(Math.Clamp(double.IsNaN(value) ? 0 : value, 0, 1) * 255);

    /// <summary>The new code of one channel for a stored value and a coverage.</summary>
    private sealed class Table(GainMapChannel before, GainMapChannel after)
    {
        private readonly bool _isSameRange = before == after;
        private readonly byte[]?[] _codes = new byte[]?[256];

        /// <summary>Returns the code whose boost is the stored one times the part of the picture that is not covered.</summary>
        /// <param name="value">The stored value in [0, 1].</param>
        /// <param name="coverage">The markup coverage.</param>
        /// <returns>The code.</returns>
        public byte Encode(double value, byte coverage)
        {
            var code = Code(value);
            if (coverage == 0 && _isSameRange)
            {
                return code;
            }

            // 8-bit maps repeat few combinations; the tables are filled per coverage on first use.
            var codes = _codes[coverage] ??= Build(coverage);
            return codes[code];
        }

        private byte[] Build(byte coverage)
        {
            var codes = new byte[256];
            var span = after.GainMapMax - after.GainMapMin;
            for (var code = 0; code < codes.Length; code++)
            {
                var boost = GainMapMath.LogBoost(code / 255.0, before) * (1 - (coverage / 255.0));
                codes[code] = span <= 0 ? (byte)code : Code(Math.Pow(Math.Clamp((boost - after.GainMapMin) / span, 0, 1), after.Gamma));
            }

            return codes;
        }
    }
}
