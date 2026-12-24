using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Color;

/// <summary>
/// Deterministically classifies a (downsampled, ≤ 64×64 recommended) image sample for PDF Dark Appearance bucket 2.
/// </summary>
/// <remarks>
/// <para>Statistics are taken over visible pixels (straight alpha ≥ <see cref="MinVisibleAlpha"/>), on sRGB-encoded values in
/// [0, 1], using a regular sub-sampling grid of at most <see cref="MaxSamples"/> pixels:</para>
/// <list type="bullet">
/// <item><b>Colourfulness</b> — Hasler &amp; Süsstrunk (2003): <c>√(σ²rg + σ²yb) + 0.3·√(μ²rg + μ²yb)</c> with
/// <c>rg = R − G</c>, <c>yb = (R + G)/2 − B</c>.</item>
/// <item><b>Entropy</b> — Shannon entropy in bits of the 256-bin histogram of luma <c>Y' = 0.2126 R' + 0.7152 G' + 0.0722 B'</c>.</item>
/// <item><b>Extremes share</b> — the fraction of pixels with <c>Y' &lt; 0.125</c> (near black) or <c>Y' &gt; 0.875</c> (near white).</item>
/// </list>
/// <para>Rules, in order: fewer than <see cref="MinVisiblePixels"/> visible pixels → <see cref="ImageContentClass.Unknown"/>;
/// colourfulness ≥ <see cref="ColorfulnessThreshold"/> → <see cref="ImageContentClass.ContinuousTone"/>; extremes share ≥
/// <see cref="BilevelExtremesShare"/> → <see cref="ImageContentClass.Bilevel"/>; entropy &lt;
/// <see cref="MonochromeEntropyBits"/> → <see cref="ImageContentClass.Monochrome"/>; otherwise (gray photographs, smooth
/// gradients) → <see cref="ImageContentClass.ContinuousTone"/>.</para>
/// </remarks>
public static class ImageContentClassifier
{
    /// <summary>The maximum number of pixels sampled.</summary>
    public const int MaxSamples = 16384;

    /// <summary>The minimum straight alpha (0–255) for a pixel to count as visible.</summary>
    public const int MinVisibleAlpha = 8;

    /// <summary>The minimum number of visible pixels needed to decide.</summary>
    public const int MinVisiblePixels = 16;

    /// <summary>The colourfulness (0–1 scale; ≈ 15/255, "not colourful" boundary of Hasler &amp; Süsstrunk) at which an image counts as colour.</summary>
    public const double ColorfulnessThreshold = 0.06;

    /// <summary>The near-black/near-white share at or above which a low-colour image is bilevel.</summary>
    public const double BilevelExtremesShare = 0.90;

    /// <summary>The luma entropy (bits) below which a low-colour image is monochrome line art rather than a gray photograph.</summary>
    public const double MonochromeEntropyBits = 5.5;

    /// <summary>Classifies an image sample.</summary>
    /// <param name="sample">The sample (any <see cref="PixelFormatKind"/>).</param>
    /// <returns>The class.</returns>
    public static ImageContentClass Classify(ImageFrameBuffer sample) => Analyze(sample).Class;

    /// <summary>Computes the statistics and the resulting class (for diagnostics and tests).</summary>
    /// <param name="sample">The sample.</param>
    /// <returns>The statistics.</returns>
    public static ImageContentStatistics Analyze(ImageFrameBuffer sample)
    {
        ArgumentNullException.ThrowIfNull(sample);
        var step = Math.Max(1, (int)Math.Ceiling(Math.Sqrt((double)sample.Width * sample.Height / MaxSamples)));
        var histogram = new long[256];
        var row = new float[sample.Width * 4];
        long n = 0, extremes = 0;
        double sumRg = 0, sumYb = 0, sumRg2 = 0, sumYb2 = 0;
        for (var y = 0; y < sample.Height; y += step)
        {
            PixelRows.Read(sample, y, row);
            for (var x = 0; x < sample.Width; x += step)
            {
                var o = x * 4;
                if (row[o + 3] * 255f < MinVisibleAlpha)
                {
                    continue;
                }

                var r = Math.Clamp(ColorSpaces.LinearToSrgb(row[o]), 0, 1);
                var g = Math.Clamp(ColorSpaces.LinearToSrgb(row[o + 1]), 0, 1);
                var b = Math.Clamp(ColorSpaces.LinearToSrgb(row[o + 2]), 0, 1);
                var luma = (0.2126 * r) + (0.7152 * g) + (0.0722 * b);
                histogram[(int)Math.Round(luma * 255.0, MidpointRounding.AwayFromZero)]++;
                if (luma < 0.125 || luma > 0.875)
                {
                    extremes++;
                }

                var rg = r - g;
                var yb = (0.5 * (r + g)) - b;
                sumRg += rg;
                sumYb += yb;
                sumRg2 += rg * rg;
                sumYb2 += yb * yb;
                n++;
            }
        }

        if (n < MinVisiblePixels)
        {
            return new ImageContentStatistics((int)n, 0, 0, 0, ImageContentClass.Unknown);
        }

        var meanRg = sumRg / n;
        var meanYb = sumYb / n;
        var varRg = Math.Max(0, (sumRg2 / n) - (meanRg * meanRg));
        var varYb = Math.Max(0, (sumYb2 / n) - (meanYb * meanYb));
        var colorfulness = Math.Sqrt(varRg + varYb) + (0.3 * Math.Sqrt((meanRg * meanRg) + (meanYb * meanYb)));
        var entropy = 0.0;
        foreach (var count in histogram)
        {
            if (count > 0)
            {
                var p = (double)count / n;
                entropy -= p * Math.Log2(p);
            }
        }

        var extremesShare = (double)extremes / n;
        var cls = colorfulness >= ColorfulnessThreshold ? ImageContentClass.ContinuousTone
            : extremesShare >= BilevelExtremesShare ? ImageContentClass.Bilevel
            : entropy < MonochromeEntropyBits ? ImageContentClass.Monochrome
            : ImageContentClass.ContinuousTone;
        return new ImageContentStatistics((int)n, colorfulness, entropy, extremesShare, cls);
    }
}

/// <summary>The statistics <see cref="ImageContentClassifier"/> bases its decision on.</summary>
/// <param name="SampledPixels">The number of visible pixels sampled.</param>
/// <param name="Colorfulness">The Hasler–Süsstrunk colourfulness on a 0–1 scale.</param>
/// <param name="LumaEntropyBits">The luma histogram entropy in bits (0–8).</param>
/// <param name="ExtremesShare">The share of near-black or near-white pixels.</param>
/// <param name="Class">The resulting class.</param>
public sealed record ImageContentStatistics(int SampledPixels, double Colorfulness, double LumaEntropyBits, double ExtremesShare, ImageContentClass Class);
