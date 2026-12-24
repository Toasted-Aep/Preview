using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Abstractions.Imaging;

/// <summary>
/// The CPU reference/fallback <see cref="IImageAdjustmentProcessor"/>: decode to straight linear light → gain map
/// (<see cref="GainMapMath"/>, bilinear map sampling) → 3×3 sharpening → <see cref="AdjustmentMath.ApplyPointOperations"/> →
/// re-encode. Rows are processed in parallel; the result is deterministic.
/// </summary>
/// <remarks>
/// <para><b>Output format</b>: an identity stack with no effective gain map (weight 0) returns an exact copy of the source.
/// Otherwise float sources keep their format; an 8-bit source whose gain map applies (weight &gt; 0) becomes
/// <see cref="PixelFormatKind.Rgba16Float"/> (linear scRGB, premultiplied) so HDR values survive; other 8-bit sources keep
/// their BGRA8 format (values above 1.0 then saturate in the 8-bit encoding only); Gray8 becomes
/// <see cref="PixelFormatKind.Bgra8Straight"/>.</para>
/// </remarks>
public sealed class CpuImageAdjustmentProcessor : IImageAdjustmentProcessor
{
    /// <inheritdoc />
    public Task<ImageFrameBuffer> ApplyAsync(ImageFrameBuffer source, GpuAdjustmentStack adjustments, GainMapImage? gainMap, double headroom, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(adjustments);
        return Task.Run(() => Apply(source, adjustments, gainMap, headroom, ct), ct);
    }

    /// <inheritdoc />
    public Task<ImageHistogram> ComputeHistogramAsync(ImageFrameBuffer source, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        return Task.Run(() => ImageHistogram.Compute(source, ct), ct);
    }

    /// <inheritdoc />
    public LevelsSuggestion AutoLevels(ImageHistogram histogram)
    {
        ArgumentNullException.ThrowIfNull(histogram);
        return histogram.SuggestLevels();
    }

    /// <summary>Synchronously applies a gain map and an adjustment stack (see the class remarks).</summary>
    /// <param name="source">The source frame.</param>
    /// <param name="adjustments">The adjustment stack.</param>
    /// <param name="gainMap">The gain map, or <see langword="null"/>.</param>
    /// <param name="headroom">The linear display headroom for the gain map (≥ 1).</param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns>The new frame.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="headroom"/> is below 1 or not finite.</exception>
    public ImageFrameBuffer Apply(ImageFrameBuffer source, GpuAdjustmentStack adjustments, GainMapImage? gainMap, double headroom, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(adjustments);
        if (!(headroom >= 1.0) || !double.IsFinite(headroom))
        {
            throw new ArgumentOutOfRangeException(nameof(headroom), headroom, "Headroom must be finite and at least 1.");
        }

        var weight = gainMap is null ? 0.0 : GainMapMath.Weight(headroom, gainMap.Metadata);
        var applyGain = gainMap is not null && (weight > 0 || !OffsetsCancel(gainMap.Metadata));
        if (!applyGain && adjustments.IsIdentity)
        {
            return source.Clone();
        }

        var format = source.Format switch
        {
            PixelFormatKind.Rgba16Float or PixelFormatKind.Rgba32Float => source.Format,
            _ when applyGain && weight > 0 => PixelFormatKind.Rgba16Float,
            PixelFormatKind.Gray8 => PixelFormatKind.Bgra8Straight,
            PixelFormatKind.Gray16 => PixelFormatKind.Rgba16Straight,
            _ => source.Format,
        };
        var output = ImageFrameBuffer.Create(source.Width, source.Height, format, source.DpiX, source.DpiY);
        output.FrameDelay = source.FrameDelay;
        var w = source.Width;
        var h = source.Height;
        var sharpen = adjustments.Sharpness != 0f;
        Parallel.For(
            0,
            h,
            new ParallelOptions { CancellationToken = ct },
            () => new float[4][] { new float[w * 4], new float[w * 4], new float[w * 4], new float[w * 4] },
            (y, _, rows) =>
            {
                var center = rows[1];
                DecodeRow(source, y, gainMap, applyGain, weight, center);
                if (sharpen)
                {
                    DecodeRow(source, Math.Max(0, y - 1), gainMap, applyGain, weight, rows[0]);
                    DecodeRow(source, Math.Min(h - 1, y + 1), gainMap, applyGain, weight, rows[2]);
                }

                var outRow = rows[3];
                for (var x = 0; x < w; x++)
                {
                    var o = x * 4;
                    var c = new LinearRgb(center[o], center[o + 1], center[o + 2]);
                    if (sharpen)
                    {
                        c = AdjustmentMath.Sharpen(c, Blur(rows, x, w), adjustments.Sharpness);
                    }

                    c = AdjustmentMath.ApplyPointOperations(c, adjustments);
                    outRow[o] = (float)c.R;
                    outRow[o + 1] = (float)c.G;
                    outRow[o + 2] = (float)c.B;
                    outRow[o + 3] = center[o + 3];
                }

                PixelRows.Write(output, y, outRow);
                return rows;
            },
            _ => { });
        ct.ThrowIfCancellationRequested();
        return output;
    }

    private static bool OffsetsCancel(GainMapMetadata m)
        => m.Red.OffsetSdr == m.Red.OffsetHdr && m.Green.OffsetSdr == m.Green.OffsetHdr && m.Blue.OffsetSdr == m.Blue.OffsetHdr;

    private static void DecodeRow(ImageFrameBuffer source, int y, GainMapImage? gainMap, bool applyGain, double weight, float[] row)
    {
        PixelRows.Read(source, y, row);
        if (!applyGain || gainMap is null)
        {
            return;
        }

        for (var x = 0; x < source.Width; x++)
        {
            var o = x * 4;
            var gain = GainMapMath.Sample(gainMap.Map, x, y, source.Width, source.Height);
            var c = GainMapMath.Apply(new LinearRgb(row[o], row[o + 1], row[o + 2]), gain, weight, gainMap.Metadata);
            row[o] = (float)c.R;
            row[o + 1] = (float)c.G;
            row[o + 2] = (float)c.B;
        }
    }

    private static LinearRgb Blur(float[][] rows, int x, int w)
    {
        double r = 0, g = 0, b = 0;
        for (var dy = 0; dy < 3; dy++)
        {
            var row = rows[dy];
            for (var dx = -1; dx <= 1; dx++)
            {
                var weight = (dy == 1 ? 2 : 1) * (dx == 0 ? 2 : 1);
                var o = Math.Clamp(x + dx, 0, w - 1) * 4;
                r += row[o] * weight;
                g += row[o + 1] * weight;
                b += row[o + 2] * weight;
            }
        }

        return new LinearRgb(r / 16.0, g / 16.0, b / 16.0);
    }
}
