using PreviewClone.Core.Abstractions.Rendering;

namespace PreviewClone.Rendering.Internal;

/// <summary>
/// The present pass's soft-knee highlight curve (CPU reference of <c>ToneMap</c> in <c>Canvas.hlsl</c>). Canvas values are
/// linear with 1.0 = SDR white; the curve is the identity up to the knee <c>K = 1 + KneeFraction·(H − 1)</c> and above it
/// the exponential shoulder <c>K + (H − K)(1 − e^{−(x − K)/(H − K)})</c>, which has slope 1 at the knee, is strictly
/// increasing and approaches the headroom <c>H</c>. At <c>H = 1</c> the knee is 1 and the curve is exactly a clamp to
/// [0, 1], i.e. the SDR output. Negative components are clamped to 0.
/// </summary>
internal static class PresentToneMap
{
    /// <summary>The share of the headroom above SDR white that is passed through unchanged.</summary>
    public const double KneeFraction = 0.75;

    /// <summary>Gets the knee for a headroom.</summary>
    /// <param name="headroom">The headroom in SDR whites (≥ 1).</param>
    /// <returns>The knee start.</returns>
    public static double Knee(double headroom) => 1.0 + (KneeFraction * (Math.Max(1.0, headroom) - 1.0));

    /// <summary>Evaluates the curve for one channel.</summary>
    /// <param name="x">The linear canvas value (1.0 = SDR white).</param>
    /// <param name="headroom">The headroom in SDR whites (≥ 1).</param>
    /// <returns>The tone-mapped value in [0, headroom].</returns>
    public static double Apply(double x, double headroom)
    {
        var h = Math.Max(1.0, headroom);
        var knee = Knee(h);
        x = double.IsNaN(x) ? 0 : Math.Max(x, 0.0);
        if (x <= knee)
        {
            return x;
        }

        var span = h - knee;
        return span > 0 ? knee + (span * (1.0 - Math.Exp(-(x - knee) / span))) : knee;
    }

    /// <summary>Gets the present constants for an output mode and HDR state.</summary>
    /// <param name="scRgbOutput">Whether the output is the FP16 scRGB swap chain.</param>
    /// <param name="state">The HDR presentation state.</param>
    /// <returns>The output scale (SDR white in scRGB units), headroom and knee.</returns>
    public static (float Scale, float Headroom, float Knee) Parameters(bool scRgbOutput, HdrPresentationState state)
    {
        if (!scRgbOutput)
        {
            return (1f, 1f, 1f);
        }

        var headroom = Math.Max(1.0, state.Headroom);
        return ((float)state.ScRgbSdrWhite, (float)headroom, (float)Knee(headroom));
    }
}
