using System.Runtime.InteropServices;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Abstractions.Imaging;

/// <summary>
/// A 256-bin histogram of R, G, B and luminance in the sRGB-encoded domain (the Levels domain), over pixels with non-zero
/// alpha, plus counts of linear values above 1.0 (HDR content; such values also land in bin 255).
/// </summary>
/// <remarks>
/// Channel bins are <c>round(clamp(encode(c), 0, 1)·255)</c> of the straight colour (8-bit sources use their code value);
/// the luminance bin uses the Rec.709 luminance of the linear colour, encoded the same way.
/// </remarks>
public sealed class ImageHistogram
{
    /// <summary>The number of bins per channel.</summary>
    public const int BinCount = 256;

    /// <summary>The fraction of pixels Auto Levels clips at each end (0.5 %).</summary>
    public const double AutoLevelsClipFraction = 0.005;

    /// <summary>The range Auto Levels clamps its midtone gamma to.</summary>
    public const double AutoLevelsMaxGammaFactor = 2.0;

    private readonly long[] _red;
    private readonly long[] _green;
    private readonly long[] _blue;
    private readonly long[] _luminance;

    /// <summary>Initializes a histogram from bin arrays (copied).</summary>
    /// <param name="red">The red bins (256).</param>
    /// <param name="green">The green bins (256).</param>
    /// <param name="blue">The blue bins (256).</param>
    /// <param name="luminance">The luminance bins (256).</param>
    /// <param name="redAboveOne">The number of pixels whose linear red exceeds 1.0.</param>
    /// <param name="greenAboveOne">The number of pixels whose linear green exceeds 1.0.</param>
    /// <param name="blueAboveOne">The number of pixels whose linear blue exceeds 1.0.</param>
    /// <param name="luminanceAboveOne">The number of pixels whose linear luminance exceeds 1.0.</param>
    /// <exception cref="ArgumentException">A bin array does not have 256 entries or holds negative counts.</exception>
    public ImageHistogram(long[] red, long[] green, long[] blue, long[] luminance, long redAboveOne = 0, long greenAboveOne = 0, long blueAboveOne = 0, long luminanceAboveOne = 0)
    {
        _red = CopyBins(red, nameof(red));
        _green = CopyBins(green, nameof(green));
        _blue = CopyBins(blue, nameof(blue));
        _luminance = CopyBins(luminance, nameof(luminance));
        if (redAboveOne < 0 || greenAboveOne < 0 || blueAboveOne < 0 || luminanceAboveOne < 0)
        {
            throw new ArgumentException("Counts must not be negative.");
        }

        RedAboveOne = redAboveOne;
        GreenAboveOne = greenAboveOne;
        BlueAboveOne = blueAboveOne;
        LuminanceAboveOne = luminanceAboveOne;
        PixelCount = _luminance.Sum();
    }

    /// <summary>Gets the red bins.</summary>
    public IReadOnlyList<long> Red => _red;

    /// <summary>Gets the green bins.</summary>
    public IReadOnlyList<long> Green => _green;

    /// <summary>Gets the blue bins.</summary>
    public IReadOnlyList<long> Blue => _blue;

    /// <summary>Gets the luminance bins.</summary>
    public IReadOnlyList<long> Luminance => _luminance;

    /// <summary>Gets the number of pixels whose linear red exceeds 1.0.</summary>
    public long RedAboveOne { get; }

    /// <summary>Gets the number of pixels whose linear green exceeds 1.0.</summary>
    public long GreenAboveOne { get; }

    /// <summary>Gets the number of pixels whose linear blue exceeds 1.0.</summary>
    public long BlueAboveOne { get; }

    /// <summary>Gets the number of pixels whose linear luminance exceeds 1.0.</summary>
    public long LuminanceAboveOne { get; }

    /// <summary>Gets the number of pixels counted (non-zero alpha).</summary>
    public long PixelCount { get; }

    /// <summary>Computes the histogram of a buffer on the CPU.</summary>
    /// <param name="source">The buffer (any <see cref="PixelFormatKind"/>).</param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns>The histogram.</returns>
    public static ImageHistogram Compute(ImageFrameBuffer source, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        var totals = new long[(4 * BinCount) + 4];
        var gate = new object();
        Parallel.For(
            0,
            source.Height,
            new ParallelOptions { CancellationToken = ct },
            () => (Bins: new long[(4 * BinCount) + 4], Row: new float[source.Width * 4]),
            (y, _, local) =>
            {
                AccumulateRow(source, y, local.Row, local.Bins);
                return local;
            },
            local =>
            {
                lock (gate)
                {
                    for (var i = 0; i < totals.Length; i++)
                    {
                        totals[i] += local.Bins[i];
                    }
                }
            });
        ct.ThrowIfCancellationRequested();
        return new ImageHistogram(
            totals[..BinCount],
            totals[BinCount..(2 * BinCount)],
            totals[(2 * BinCount)..(3 * BinCount)],
            totals[(3 * BinCount)..(4 * BinCount)],
            totals[4 * BinCount],
            totals[(4 * BinCount) + 1],
            totals[(4 * BinCount) + 2],
            totals[(4 * BinCount) + 3]);
    }

    /// <summary>Returns the smallest luminance bin at which the cumulative count reaches <paramref name="fraction"/> of the pixels.</summary>
    /// <param name="fraction">The fraction in [0, 1].</param>
    /// <returns>The bin index, or −1 when the histogram is empty.</returns>
    public int LuminancePercentileBin(double fraction)
    {
        if (PixelCount == 0)
        {
            return -1;
        }

        var target = Math.Clamp(fraction, 0.0, 1.0) * PixelCount;
        long cumulative = 0;
        for (var i = 0; i < BinCount; i++)
        {
            cumulative += _luminance[i];
            if (cumulative >= target && cumulative > 0)
            {
                return i;
            }
        }

        return BinCount - 1;
    }

    /// <summary>
    /// The Auto Levels rule: black = luminance bin at <see cref="AutoLevelsClipFraction"/>, white = bin at
    /// 1 − <see cref="AutoLevelsClipFraction"/> (both / 255); gamma maps the median to encoded 0.5
    /// (<c>gamma = ln t / ln 0.5</c> with <c>t = (median − black)/(white − black)</c>), clamped to
    /// [1/<see cref="AutoLevelsMaxGammaFactor"/>, <see cref="AutoLevelsMaxGammaFactor"/>]. Empty or flat histograms (white
    /// not above black) give <see cref="LevelsSuggestion.Identity"/>.
    /// </summary>
    /// <returns>The suggestion.</returns>
    public LevelsSuggestion SuggestLevels()
    {
        var lo = LuminancePercentileBin(AutoLevelsClipFraction);
        var hi = LuminancePercentileBin(1.0 - AutoLevelsClipFraction);
        if (lo < 0 || hi <= lo)
        {
            return LevelsSuggestion.Identity;
        }

        var black = lo / 255.0;
        var white = hi / 255.0;
        var median = LuminancePercentileBin(0.5) / 255.0;
        var t = (median - black) / (white - black);
        var gamma = t is > 0 and < 1 ? Math.Log(t) / Math.Log(0.5) : 1.0;
        gamma = Math.Clamp(gamma, 1.0 / AutoLevelsMaxGammaFactor, AutoLevelsMaxGammaFactor);
        return new LevelsSuggestion((float)black, (float)gamma, (float)white);
    }

    private static void AccumulateRow(ImageFrameBuffer source, int y, float[] row, long[] bins)
    {
        if (source.Format is PixelFormatKind.Bgra8Straight or PixelFormatKind.Bgra8Premultiplied or PixelFormatKind.Gray8)
        {
            AccumulateRow8(source.GetRowReadOnly(y), source.Format, bins);
            return;
        }

        if (source.Format.IsInteger16())
        {
            // The 256 bins hold 8-bit codes, so 16-bit pixels count as their rounded 8-bit values (never above SDR white).
            var narrow = MemoryMarshal.AsBytes(row.AsSpan());
            if (source.Format == PixelFormatKind.Gray16)
            {
                SixteenBitPixels.NarrowGrayRow(source.GetRowReadOnly(y), narrow[..source.Width]);
                AccumulateRow8(narrow[..source.Width], PixelFormatKind.Gray8, bins);
            }
            else
            {
                SixteenBitPixels.NarrowStraightRow(source.GetRowReadOnly(y), narrow[..(source.Width * 4)]);
                AccumulateRow8(narrow[..(source.Width * 4)], PixelFormatKind.Bgra8Straight, bins);
            }

            return;
        }

        PixelRows.Read(source, y, row);
        for (var x = 0; x < source.Width; x++)
        {
            var o = x * 4;
            if (!(row[o + 3] > 0))
            {
                continue;
            }

            double r = row[o], g = row[o + 1], b = row[o + 2];
            var lum = (0.2126 * r) + (0.7152 * g) + (0.0722 * b);
            bins[Bin(r)]++;
            bins[BinCount + Bin(g)]++;
            bins[(2 * BinCount) + Bin(b)]++;
            bins[(3 * BinCount) + Bin(lum)]++;
            bins[4 * BinCount] += r > 1.0 ? 1 : 0;
            bins[(4 * BinCount) + 1] += g > 1.0 ? 1 : 0;
            bins[(4 * BinCount) + 2] += b > 1.0 ? 1 : 0;
            bins[(4 * BinCount) + 3] += lum > 1.0 ? 1 : 0;
        }
    }

    private static void AccumulateRow8(ReadOnlySpan<byte> row, PixelFormatKind format, long[] bins)
    {
        if (format == PixelFormatKind.Gray8)
        {
            foreach (var v in row)
            {
                bins[v]++;
                bins[BinCount + v]++;
                bins[(2 * BinCount) + v]++;
                bins[(3 * BinCount) + v]++;
            }

            return;
        }

        var premultiplied = format == PixelFormatKind.Bgra8Premultiplied;
        for (var i = 0; i < row.Length; i += 4)
        {
            var a = row[i + 3];
            if (a == 0)
            {
                continue;
            }

            int b = row[i], g = row[i + 1], r = row[i + 2];
            if (premultiplied && a < 255)
            {
                r = Math.Min(255, ((r * 255) + (a / 2)) / a);
                g = Math.Min(255, ((g * 255) + (a / 2)) / a);
                b = Math.Min(255, ((b * 255) + (a / 2)) / a);
            }

            var lum = (0.2126 * ColorSpaces.SrgbByteToLinear((byte)r)) + (0.7152 * ColorSpaces.SrgbByteToLinear((byte)g)) + (0.0722 * ColorSpaces.SrgbByteToLinear((byte)b));
            bins[r]++;
            bins[BinCount + g]++;
            bins[(2 * BinCount) + b]++;
            bins[(3 * BinCount) + Bin(lum)]++;
        }
    }

    private static int Bin(double linear)
    {
        var e = ColorSpaces.LinearToSrgb(linear);
        return double.IsNaN(e) ? 0 : (int)Math.Round(Math.Clamp(e, 0.0, 1.0) * 255.0, MidpointRounding.AwayFromZero);
    }

    private static long[] CopyBins(long[] bins, string name)
    {
        ArgumentNullException.ThrowIfNull(bins, name);
        if (bins.Length != BinCount || bins.Any(c => c < 0))
        {
            throw new ArgumentException("A histogram channel must have 256 non-negative bins.", name);
        }

        return (long[])bins.Clone();
    }
}
