using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Color;

/// <summary>
/// The per-pixel reference for the whole <see cref="GpuAdjustmentStack"/>, in unbounded straight-alpha linear light
/// (sRGB primaries). The renderer's tile shader and <see cref="Abstractions.Imaging.CpuImageAdjustmentProcessor"/> follow
/// it exactly.
/// </summary>
/// <remarks>
/// <para><b>Order</b>: (gain map) → <see cref="Sharpen"/> (3×3, on the linear source) → <see cref="ApplyLevels"/> →
/// <see cref="ApplyExposure"/> → <see cref="ApplyWhiteBalance"/> → <see cref="ApplyHighlightsShadows"/> →
/// <see cref="ApplyContrast"/> → <see cref="ApplySaturation"/> → <see cref="ApplySepia"/>. A neutral control is skipped, so
/// the identity stack returns its input bit for bit.</para>
/// <para><b>No clipping above 1.0</b>: no stage clamps high values. Only Levels maps an explicit range (its white point
/// goes to 1.0 and brighter values continue above 1.0); Levels also floors values below its black point at 0.</para>
/// </remarks>
public static class AdjustmentMath
{
    /// <summary>Scene-referred mid gray (the pivot of the highlight/shadow windows).</summary>
    public const double MidGray = 0.18;

    /// <summary>The white-balance gain range in stops at Temperature = ±1 (red up/blue down, or the reverse).</summary>
    public const double TemperatureStops = 0.3;

    /// <summary>The white-balance gain range in stops at Tint = ±1 (positive = magenta, i.e. green down).</summary>
    public const double TintStops = 0.3;

    /// <summary>The luminance change in stops at Highlights = ±1 for fully weighted highlights.</summary>
    public const double HighlightStops = 1.0;

    /// <summary>The luminance change in stops at Shadows = ±1 for fully weighted shadows.</summary>
    public const double ShadowStops = 1.0;

    /// <summary>The S-curve strength at Contrast = ±1 (keeps the curve monotonic).</summary>
    public const double ContrastStrength = 0.75;

    /// <summary>The unsharp-mask gain at Sharpness = 1: <c>out = p + SharpenGain·amount·(p − blur)</c>.</summary>
    public const double SharpenGain = 2.0;

    private static readonly double HighlightWindowEnd = Math.Log2(1.0 / MidGray);
    private static readonly double ShadowWindowStart = Math.Log2(0.02 / MidGray);
    private static readonly LinearRgb SepiaTone = NormalizeLuminance(new LinearRgb(1.0, 0.7, 0.4));

    /// <summary>Applies every point operation of the stack (all but Sharpness) in the documented order.</summary>
    /// <param name="color">The linear colour.</param>
    /// <param name="stack">The stack.</param>
    /// <returns>The adjusted colour.</returns>
    public static LinearRgb ApplyPointOperations(LinearRgb color, GpuAdjustmentStack stack)
    {
        ArgumentNullException.ThrowIfNull(stack);
        var c = ApplyLevels(color, stack.LevelsBlack, stack.LevelsGamma, stack.LevelsWhite);
        c = ApplyExposure(c, stack.Exposure);
        c = ApplyWhiteBalance(c, stack.Temperature, stack.Tint);
        c = ApplyHighlightsShadows(c, stack.Highlights, stack.Shadows);
        c = ApplyContrast(c, stack.Contrast);
        c = ApplySaturation(c, stack.Saturation);
        return ApplySepia(c, stack.Sepia);
    }

    /// <summary>
    /// Levels per channel in the sRGB-encoded domain (the histogram's domain): <c>t = (v − black)/(white − black)</c>,
    /// <c>t ≤ 0 → 0</c>, <c>v' = t^(1/gamma)</c> (gamma &gt; 1 brightens midtones; t &gt; 1 continues above 1.0).
    /// </summary>
    /// <param name="color">The linear colour.</param>
    /// <param name="black">The black point in encoded units [0, 1].</param>
    /// <param name="gamma">The midtone gamma (clamped to [0.01, 100]).</param>
    /// <param name="white">The white point in encoded units (forced at least 1/1024 above black).</param>
    /// <returns>The adjusted colour.</returns>
    public static LinearRgb ApplyLevels(LinearRgb color, float black, float gamma, float white)
    {
        if (black == 0f && gamma == 1f && white == 1f)
        {
            return color;
        }

        return new LinearRgb(LevelsChannel(color.R, black, gamma, white), LevelsChannel(color.G, black, gamma, white), LevelsChannel(color.B, black, gamma, white));
    }

    /// <summary>Applies Levels to one linear channel value (see <see cref="ApplyLevels"/>).</summary>
    /// <param name="linear">The linear value.</param>
    /// <param name="black">The black point.</param>
    /// <param name="gamma">The midtone gamma.</param>
    /// <param name="white">The white point.</param>
    /// <returns>The adjusted linear value.</returns>
    public static double LevelsChannel(double linear, float black, float gamma, float white)
    {
        var range = Math.Max((double)white - black, 1.0 / 1024.0);
        var g = Math.Clamp(float.IsNaN(gamma) ? 1.0 : gamma, 0.01, 100.0);
        var t = (ColorSpaces.LinearToSrgb(linear) - black) / range;
        if (!(t > 0))
        {
            return 0;
        }

        return ColorSpaces.SrgbToLinear(g == 1.0 ? t : Math.Pow(t, 1.0 / g));
    }

    /// <summary>Exposure: multiplies linear light by <c>2^stops</c>.</summary>
    /// <param name="color">The linear colour.</param>
    /// <param name="stops">The exposure in EV stops.</param>
    /// <returns>The adjusted colour.</returns>
    public static LinearRgb ApplyExposure(LinearRgb color, float stops)
        => stops == 0f ? color : color * Math.Pow(2.0, stops);

    /// <summary>
    /// The white-balance gains: <c>R·2^(TemperatureStops·T)</c>, <c>G·2^(−TintStops·Tint)</c>, <c>B·2^(−TemperatureStops·T)</c>,
    /// normalised so the luminance of white is unchanged.
    /// </summary>
    /// <param name="temperature">The temperature in [−1, 1] (positive = warmer).</param>
    /// <param name="tint">The tint in [−1, 1] (positive = magenta).</param>
    /// <returns>The per-channel gains.</returns>
    public static LinearRgb WhiteBalanceGains(float temperature, float tint)
        => NormalizeLuminance(new LinearRgb(
            Math.Pow(2.0, TemperatureStops * temperature),
            Math.Pow(2.0, -TintStops * tint),
            Math.Pow(2.0, -TemperatureStops * temperature)));

    /// <summary>Applies temperature and tint as white-balance gains (see <see cref="WhiteBalanceGains"/>).</summary>
    /// <param name="color">The linear colour.</param>
    /// <param name="temperature">The temperature.</param>
    /// <param name="tint">The tint.</param>
    /// <returns>The adjusted colour.</returns>
    public static LinearRgb ApplyWhiteBalance(LinearRgb color, float temperature, float tint)
        => temperature == 0f && tint == 0f ? color : color * WhiteBalanceGains(temperature, tint);

    /// <summary>
    /// Returns the temperature and tint that make <paramref name="grayPoint"/> neutral (gray-point eyedropper), clamped to
    /// [−1, 1]; (0, 0) when a component is not positive.
    /// </summary>
    /// <param name="grayPoint">The sampled linear colour that should be gray.</param>
    /// <returns>The temperature and tint.</returns>
    public static (float Temperature, float Tint) GrayPointToWhiteBalance(LinearRgb grayPoint)
    {
        if (!(grayPoint.R > 0 && grayPoint.G > 0 && grayPoint.B > 0))
        {
            return (0f, 0f);
        }

        var lr = Math.Log2(grayPoint.R);
        var lg = Math.Log2(grayPoint.G);
        var lb = Math.Log2(grayPoint.B);
        var temperature = (lb - lr) / (2 * TemperatureStops);
        var tint = (lg - (0.5 * (lr + lb))) / TintStops;
        return ((float)Math.Clamp(temperature, -1, 1), (float)Math.Clamp(tint, -1, 1));
    }

    /// <summary>
    /// Highlights and shadows on luminance in the log2 domain around <see cref="MidGray"/>, scaling RGB by the luminance
    /// ratio (hue and saturation kept). With <c>e = log2(Y / 0.18)</c>: highlight weight <c>smoothstep(0, log2(1/0.18), e)</c>
    /// (1 above SDR white, so HDR values scale smoothly and are never clipped), shadow weight
    /// <c>1 − smoothstep(log2(0.02/0.18), 0, e)</c>; <c>Y' = Y·2^(HighlightStops·h·wh + ShadowStops·s·ws)</c>. Monotonic for
    /// all inputs in [−1, 1]; black stays black.
    /// </summary>
    /// <param name="color">The linear colour.</param>
    /// <param name="highlights">The highlights amount in [−1, 1] (negative recovers highlights).</param>
    /// <param name="shadows">The shadows amount in [−1, 1] (positive lifts shadows).</param>
    /// <returns>The adjusted colour.</returns>
    public static LinearRgb ApplyHighlightsShadows(LinearRgb color, float highlights, float shadows)
    {
        if (highlights == 0f && shadows == 0f)
        {
            return color;
        }

        var y = color.Luminance;
        if (!(y > 0))
        {
            return color;
        }

        var e = Math.Log2(y / MidGray);
        var wh = SmoothStep(0, HighlightWindowEnd, e);
        var ws = 1.0 - SmoothStep(ShadowWindowStart, 0, e);
        var stops = (HighlightStops * highlights * wh) + (ShadowStops * shadows * ws);
        return color * Math.Pow(2.0, stops);
    }

    /// <summary>
    /// Contrast as an S-curve on luminance in the sRGB-encoded domain, pivoting at encoded 0.5, scaling RGB by the luminance
    /// ratio: <c>f(p) = p + c·k·p(1 − p)(2p − 1)</c> on [0, 1] (0 and 1 fixed, monotonic for |c| ≤ 1 with
    /// k = <see cref="ContrastStrength"/>), continued above 1.0 by the tangent line <c>1 + (1 − c·k)(p − 1)</c>, so HDR values
    /// are never clipped.
    /// </summary>
    /// <param name="color">The linear colour.</param>
    /// <param name="contrast">The contrast in [−1, 1].</param>
    /// <returns>The adjusted colour.</returns>
    public static LinearRgb ApplyContrast(LinearRgb color, float contrast)
    {
        if (contrast == 0f)
        {
            return color;
        }

        var y = color.Luminance;
        if (!(y > 0))
        {
            return color;
        }

        var p = ColorSpaces.LinearToSrgb(y);
        var y2 = ColorSpaces.SrgbToLinear(ContrastCurve(p, contrast));
        return color * (y2 / y);
    }

    /// <summary>The contrast curve on an encoded value (see <see cref="ApplyContrast"/>).</summary>
    /// <param name="encoded">The encoded value (≥ 0).</param>
    /// <param name="contrast">The contrast in [−1, 1] (clamped).</param>
    /// <returns>The mapped encoded value.</returns>
    public static double ContrastCurve(double encoded, float contrast)
    {
        var ck = Math.Clamp(contrast, -1f, 1f) * ContrastStrength;
        if (encoded > 1.0)
        {
            return 1.0 + ((1.0 - ck) * (encoded - 1.0));
        }

        var p = Math.Max(0.0, encoded);
        return p + (ck * p * (1.0 - p) * ((2.0 * p) - 1.0));
    }

    /// <summary>Saturation in linear light around luminance: <c>x' = Y + (x − Y)·(1 + s)</c> (s = −1 is grayscale).</summary>
    /// <param name="color">The linear colour.</param>
    /// <param name="saturation">The saturation in [−1, 1].</param>
    /// <returns>The adjusted colour.</returns>
    public static LinearRgb ApplySaturation(LinearRgb color, float saturation)
    {
        if (saturation == 0f)
        {
            return color;
        }

        var y = color.Luminance;
        var gray = new LinearRgb(y, y, y);
        return gray + ((color - gray) * (1.0 + saturation));
    }

    /// <summary>
    /// Sepia: mixes towards <c>Y·tone</c>, where tone is linear (1, 0.7, 0.4) normalised to unit luminance (so luminance is
    /// preserved; bright values may exceed 1.0 in red, unclipped).
    /// </summary>
    /// <param name="color">The linear colour.</param>
    /// <param name="amount">The mix amount in [0, 1].</param>
    /// <returns>The adjusted colour.</returns>
    public static LinearRgb ApplySepia(LinearRgb color, float amount)
        => amount == 0f ? color : LinearRgb.Lerp(color, SepiaTone * color.Luminance, amount);

    /// <summary>
    /// The unsharp mask: <c>out = p + SharpenGain·amount·(p − blur)</c>, where <c>blur</c> is the 3×3 binomial blur
    /// <c>[1 2 1; 2 4 2; 1 2 1]/16</c> of the linear source with clamped edges. Not clamped.
    /// </summary>
    /// <param name="center">The centre pixel.</param>
    /// <param name="blurred">The 3×3 binomial blur at the centre.</param>
    /// <param name="amount">The sharpness in [0, 1].</param>
    /// <returns>The sharpened colour.</returns>
    public static LinearRgb Sharpen(LinearRgb center, LinearRgb blurred, float amount)
        => amount == 0f ? center : center + ((center - blurred) * (SharpenGain * amount));

    /// <summary>Hermite smoothstep <c>t²(3 − 2t)</c> of <c>(x − edge0)/(edge1 − edge0)</c> clamped to [0, 1].</summary>
    /// <param name="edge0">The lower edge.</param>
    /// <param name="edge1">The upper edge.</param>
    /// <param name="x">The input.</param>
    /// <returns>The eased value.</returns>
    public static double SmoothStep(double edge0, double edge1, double x)
    {
        var t = Math.Clamp((x - edge0) / (edge1 - edge0), 0.0, 1.0);
        return t * t * (3.0 - (2.0 * t));
    }

    private static LinearRgb NormalizeLuminance(LinearRgb c) => c * (1.0 / c.Luminance);
}
