using System.Globalization;

namespace PreviewClone.Core.Color;

/// <summary>
/// A linear-light RGB triple with sRGB/Rec.709 primaries (scRGB when values leave [0, 1]). Values are unbounded: 1.0 is
/// SDR reference white and HDR content exceeds it.
/// </summary>
/// <param name="R">Red.</param>
/// <param name="G">Green.</param>
/// <param name="B">Blue.</param>
public readonly record struct LinearRgb(double R, double G, double B)
{
    /// <summary>Gets black (0, 0, 0).</summary>
    public static LinearRgb Black => default;

    /// <summary>Gets SDR reference white (1, 1, 1).</summary>
    public static LinearRgb White => new(1, 1, 1);

    /// <summary>Gets the Rec.709 relative luminance <c>0.2126 R + 0.7152 G + 0.0722 B</c>.</summary>
    public double Luminance => (0.2126 * R) + (0.7152 * G) + (0.0722 * B);

    /// <summary>Gets the largest component.</summary>
    public double Max => Math.Max(R, Math.Max(G, B));

    /// <summary>Multiplies every component by a scalar.</summary>
    /// <param name="c">The colour.</param>
    /// <param name="s">The scale.</param>
    /// <returns>The scaled colour.</returns>
    public static LinearRgb operator *(LinearRgb c, double s) => new(c.R * s, c.G * s, c.B * s);

    /// <summary>Multiplies component-wise.</summary>
    /// <param name="a">The first colour.</param>
    /// <param name="b">The second colour.</param>
    /// <returns>The product.</returns>
    public static LinearRgb operator *(LinearRgb a, LinearRgb b) => new(a.R * b.R, a.G * b.G, a.B * b.B);

    /// <summary>Adds component-wise.</summary>
    /// <param name="a">The first colour.</param>
    /// <param name="b">The second colour.</param>
    /// <returns>The sum.</returns>
    public static LinearRgb operator +(LinearRgb a, LinearRgb b) => new(a.R + b.R, a.G + b.G, a.B + b.B);

    /// <summary>Subtracts component-wise.</summary>
    /// <param name="a">The first colour.</param>
    /// <param name="b">The second colour.</param>
    /// <returns>The difference.</returns>
    public static LinearRgb operator -(LinearRgb a, LinearRgb b) => new(a.R - b.R, a.G - b.G, a.B - b.B);

    /// <summary>Linearly interpolates between two colours.</summary>
    /// <param name="a">The colour at <paramref name="t"/> = 0.</param>
    /// <param name="b">The colour at <paramref name="t"/> = 1.</param>
    /// <param name="t">The interpolation factor.</param>
    /// <returns>The interpolated colour.</returns>
    public static LinearRgb Lerp(LinearRgb a, LinearRgb b, double t) => a + ((b - a) * t);

    /// <summary>Returns <see langword="true"/> when every component is within <paramref name="tolerance"/> of <paramref name="other"/>.</summary>
    /// <param name="other">The colour to compare with.</param>
    /// <param name="tolerance">The absolute tolerance.</param>
    /// <returns>Whether the colours are near.</returns>
    public bool IsNear(LinearRgb other, double tolerance = 1e-9)
        => Math.Abs(R - other.R) <= tolerance && Math.Abs(G - other.G) <= tolerance && Math.Abs(B - other.B) <= tolerance;

    /// <inheritdoc />
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"rgb({R:0.#####}, {G:0.#####}, {B:0.#####})");
}

/// <summary>A colour in Björn Ottosson's OKLab space (L ≈ perceived lightness in [0, 1] for SDR colours).</summary>
/// <param name="L">Lightness.</param>
/// <param name="A">Green–red axis.</param>
/// <param name="B">Blue–yellow axis.</param>
public readonly record struct OkLab(double L, double A, double B)
{
    /// <summary>Gets the chroma <c>√(a² + b²)</c>.</summary>
    public double Chroma => Math.Sqrt((A * A) + (B * B));

    /// <inheritdoc />
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"oklab({L:0.#####} {A:0.#####} {B:0.#####})");
}

/// <summary>A colour in OKLCH, the polar form of <see cref="OkLab"/>.</summary>
/// <param name="L">Lightness.</param>
/// <param name="C">Chroma (≥ 0).</param>
/// <param name="H">Hue in degrees, in [0, 360) (0 for achromatic colours).</param>
public readonly record struct OkLch(double L, double C, double H)
{
    /// <summary>Returns the smallest absolute difference between two hues in degrees, in [0, 180].</summary>
    /// <param name="h1">The first hue in degrees.</param>
    /// <param name="h2">The second hue in degrees.</param>
    /// <returns>The hue distance.</returns>
    public static double HueDistance(double h1, double h2)
    {
        var d = Math.Abs(h1 - h2) % 360.0;
        return d > 180.0 ? 360.0 - d : d;
    }

    /// <inheritdoc />
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"oklch({L:0.#####} {C:0.#####} {H:0.##})");
}
