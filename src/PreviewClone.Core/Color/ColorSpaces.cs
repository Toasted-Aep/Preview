using PreviewClone.Core.Abstractions.Annotations;

namespace PreviewClone.Core.Color;

/// <summary>
/// Reference colour-space conversions: the exact IEC 61966-2-1 sRGB transfer function (extended sign-symmetrically and
/// past 1.0 for scRGB), linear sRGB ↔ OKLab with Björn Ottosson's published matrices, and OKLab ↔ OKLCH. Shaders mirror
/// these formulas and are tested against them.
/// </summary>
public static class ColorSpaces
{
    private static readonly float[] SrgbToLinearLut = BuildLut();

    /// <summary>Decodes one sRGB-encoded component to linear light.</summary>
    /// <param name="encoded">The encoded value (1.0 = white; values outside [0, 1] are extended sign-symmetrically).</param>
    /// <returns>The linear value.</returns>
    public static double SrgbToLinear(double encoded)
    {
        var a = Math.Abs(encoded);
        var l = a <= 0.04045 ? a / 12.92 : Math.Pow((a + 0.055) / 1.055, 2.4);
        return encoded < 0 ? -l : l;
    }

    /// <summary>Encodes one linear component with the sRGB transfer function.</summary>
    /// <param name="linear">The linear value (values outside [0, 1] are extended sign-symmetrically).</param>
    /// <returns>The encoded value.</returns>
    public static double LinearToSrgb(double linear)
    {
        var a = Math.Abs(linear);
        var e = a <= 0.0031308 ? a * 12.92 : (1.055 * Math.Pow(a, 1.0 / 2.4)) - 0.055;
        return linear < 0 ? -e : e;
    }

    /// <summary>Decodes an 8-bit sRGB code value to linear light (table lookup).</summary>
    /// <param name="encoded">The code value.</param>
    /// <returns>The linear value in [0, 1].</returns>
    public static float SrgbByteToLinear(byte encoded) => SrgbToLinearLut[encoded];

    /// <summary>Encodes a linear value to the nearest 8-bit sRGB code value (clamped; NaN becomes 0).</summary>
    /// <param name="linear">The linear value.</param>
    /// <returns>The code value.</returns>
    public static byte LinearToSrgbByte(double linear)
    {
        var e = LinearToSrgb(linear) * 255.0;
        return double.IsNaN(e) ? (byte)0 : (byte)Math.Clamp(Math.Round(e, MidpointRounding.AwayFromZero), 0, 255);
    }

    /// <summary>Decodes an 8-bit sRGB colour to linear light (alpha ignored).</summary>
    /// <param name="color">The colour.</param>
    /// <returns>The linear colour.</returns>
    public static LinearRgb ToLinear(ColorRgba color)
        => new(SrgbToLinearLut[color.R], SrgbToLinearLut[color.G], SrgbToLinearLut[color.B]);

    /// <summary>Encodes a linear colour to 8-bit sRGB (each component clamped to the code range).</summary>
    /// <param name="color">The linear colour.</param>
    /// <param name="alpha">The alpha to attach.</param>
    /// <returns>The encoded colour.</returns>
    public static ColorRgba ToSrgb(LinearRgb color, byte alpha = 255)
        => new(LinearToSrgbByte(color.R), LinearToSrgbByte(color.G), LinearToSrgbByte(color.B), alpha);

    /// <summary>Converts linear sRGB to OKLab (Ottosson's M1, cube root, M2).</summary>
    /// <param name="c">The linear colour (any range; the cube root is sign-preserving).</param>
    /// <returns>The OKLab colour.</returns>
    public static OkLab LinearSrgbToOkLab(LinearRgb c)
    {
        var l = (0.4122214708 * c.R) + (0.5363325363 * c.G) + (0.0514459929 * c.B);
        var m = (0.2119034982 * c.R) + (0.6806995451 * c.G) + (0.1073969566 * c.B);
        var s = (0.0883024619 * c.R) + (0.2817188376 * c.G) + (0.6299787005 * c.B);
        var l_ = Math.Cbrt(l);
        var m_ = Math.Cbrt(m);
        var s_ = Math.Cbrt(s);
        return new OkLab(
            (0.2104542553 * l_) + (0.7936177850 * m_) - (0.0040720468 * s_),
            (1.9779984951 * l_) - (2.4285922050 * m_) + (0.4505937099 * s_),
            (0.0259040371 * l_) + (0.7827717662 * m_) - (0.8086757660 * s_));
    }

    /// <summary>Converts OKLab to linear sRGB (inverse matrices; the result may leave [0, 1] when out of gamut).</summary>
    /// <param name="c">The OKLab colour.</param>
    /// <returns>The linear colour.</returns>
    public static LinearRgb OkLabToLinearSrgb(OkLab c)
    {
        var l_ = c.L + (0.3963377774 * c.A) + (0.2158037573 * c.B);
        var m_ = c.L - (0.1055613458 * c.A) - (0.0638541728 * c.B);
        var s_ = c.L - (0.0894841775 * c.A) - (1.2914855480 * c.B);
        var l = l_ * l_ * l_;
        var m = m_ * m_ * m_;
        var s = s_ * s_ * s_;
        return new LinearRgb(
            (4.0767416621 * l) - (3.3077115913 * m) + (0.2309699292 * s),
            (-1.2684380046 * l) + (2.6097574011 * m) - (0.3413193965 * s),
            (-0.0041960863 * l) - (0.7034186147 * m) + (1.7076147010 * s));
    }

    /// <summary>Converts OKLab to OKLCH (hue in degrees in [0, 360); achromatic colours get hue 0).</summary>
    /// <param name="c">The OKLab colour.</param>
    /// <returns>The OKLCH colour.</returns>
    public static OkLch ToOkLch(OkLab c)
    {
        var chroma = c.Chroma;
        if (chroma < 1e-12)
        {
            return new OkLch(c.L, 0, 0);
        }

        var h = Math.Atan2(c.B, c.A) * (180.0 / Math.PI);
        if (h < 0)
        {
            h += 360.0;
        }

        return new OkLch(c.L, chroma, h >= 360.0 ? 0 : h);
    }

    /// <summary>Converts OKLCH to OKLab.</summary>
    /// <param name="c">The OKLCH colour.</param>
    /// <returns>The OKLab colour.</returns>
    public static OkLab ToOkLab(OkLch c)
    {
        var rad = c.H * (Math.PI / 180.0);
        return new OkLab(c.L, c.C * Math.Cos(rad), c.C * Math.Sin(rad));
    }

    /// <summary>Converts an 8-bit sRGB colour to OKLab (alpha ignored).</summary>
    /// <param name="color">The colour.</param>
    /// <returns>The OKLab colour.</returns>
    public static OkLab SrgbToOkLab(ColorRgba color) => LinearSrgbToOkLab(ToLinear(color));

    /// <summary>Converts OKLab to 8-bit sRGB (components clamped; use <see cref="FitChromaToSrgbGamut"/> first to avoid hue shifts).</summary>
    /// <param name="color">The OKLab colour.</param>
    /// <param name="alpha">The alpha to attach.</param>
    /// <returns>The encoded colour.</returns>
    public static ColorRgba OkLabToSrgb(OkLab color, byte alpha = 255) => ToSrgb(OkLabToLinearSrgb(color), alpha);

    /// <summary>Returns <see langword="true"/> when every component lies in [−tolerance, 1 + tolerance].</summary>
    /// <param name="c">The linear colour.</param>
    /// <param name="tolerance">The tolerance.</param>
    /// <returns>Whether the colour is inside the sRGB gamut.</returns>
    public static bool IsInSrgbGamut(LinearRgb c, double tolerance = 1e-7)
        => c.R >= -tolerance && c.G >= -tolerance && c.B >= -tolerance
           && c.R <= 1 + tolerance && c.G <= 1 + tolerance && c.B <= 1 + tolerance;

    /// <summary>
    /// Reduces chroma at constant lightness and hue until the colour fits the sRGB gamut (bisection, 1e-6 precision). L is
    /// clamped to [0, 1]; colours already inside the gamut are returned unchanged.
    /// </summary>
    /// <param name="c">The OKLCH colour.</param>
    /// <returns>The in-gamut colour with the same hue.</returns>
    public static OkLch FitChromaToSrgbGamut(OkLch c)
    {
        var l = Math.Clamp(c.L, 0.0, 1.0);
        if (l <= 0.0 || l >= 1.0 || c.C <= 0)
        {
            return new OkLch(l, 0, c.H);
        }

        var candidate = new OkLch(l, c.C, c.H);
        if (IsInSrgbGamut(OkLabToLinearSrgb(ToOkLab(candidate))))
        {
            return candidate;
        }

        double lo = 0, hi = c.C;
        while (hi - lo > 1e-6)
        {
            var mid = 0.5 * (lo + hi);
            if (IsInSrgbGamut(OkLabToLinearSrgb(ToOkLab(new OkLch(l, mid, c.H)))))
            {
                lo = mid;
            }
            else
            {
                hi = mid;
            }
        }

        return new OkLch(l, lo, c.H);
    }

    private static float[] BuildLut()
    {
        var lut = new float[256];
        for (var i = 0; i < 256; i++)
        {
            lut[i] = (float)SrgbToLinear(i / 255.0);
        }

        return lut;
    }
}
