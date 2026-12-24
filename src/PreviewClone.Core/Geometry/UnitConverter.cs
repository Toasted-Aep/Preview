namespace PreviewClone.Core.Geometry;

/// <summary>Converts lengths between pixels and the other <see cref="LengthUnit"/>s.</summary>
/// <remarks>
/// Physical units need a resolution (<c>dpi</c>, pixels per inch). <see cref="LengthUnit.Percent"/> needs the pixel
/// length that corresponds to 100 % (<c>percentBasisPixels</c>). Parameters a conversion does not need are ignored.
/// </remarks>
public static class UnitConverter
{
    /// <summary>Points per inch (PDF user space unit).</summary>
    public const double PointsPerInch = 72.0;

    /// <summary>Millimetres per inch.</summary>
    public const double MillimetersPerInch = 25.4;

    /// <summary>Centimetres per inch.</summary>
    public const double CentimetersPerInch = 2.54;

    /// <summary>Device-independent pixels per inch (WinUI DIP, 96 DPI).</summary>
    public const double DipsPerInch = 96.0;

    /// <summary>Converts <paramref name="value"/> expressed in <paramref name="unit"/> to pixels.</summary>
    /// <param name="value">The length.</param>
    /// <param name="unit">The unit of <paramref name="value"/>.</param>
    /// <param name="dpi">The resolution in pixels per inch (physical units only; must be &gt; 0).</param>
    /// <param name="percentBasisPixels">The pixel length equal to 100 % (percent only).</param>
    /// <returns>The length in pixels.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A required <paramref name="dpi"/> is not positive and finite.</exception>
    public static double ToPixels(double value, LengthUnit unit, double dpi, double percentBasisPixels = 0)
        => unit switch
        {
            LengthUnit.Pixels => value,
            LengthUnit.Percent => value / 100.0 * percentBasisPixels,
            LengthUnit.Points => value / PointsPerInch * RequireDpi(dpi),
            LengthUnit.Inches => value * RequireDpi(dpi),
            LengthUnit.Centimeters => value / CentimetersPerInch * RequireDpi(dpi),
            LengthUnit.Millimeters => value / MillimetersPerInch * RequireDpi(dpi),
            _ => throw new ArgumentOutOfRangeException(nameof(unit), unit, "Unknown length unit."),
        };

    /// <summary>Converts a length in pixels to <paramref name="unit"/>.</summary>
    /// <param name="pixels">The length in pixels.</param>
    /// <param name="unit">The target unit.</param>
    /// <param name="dpi">The resolution in pixels per inch (physical units only; must be &gt; 0).</param>
    /// <param name="percentBasisPixels">The pixel length equal to 100 % (percent only; must not be 0).</param>
    /// <returns>The length in <paramref name="unit"/>.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A required parameter is not usable.</exception>
    public static double FromPixels(double pixels, LengthUnit unit, double dpi, double percentBasisPixels = 0)
        => unit switch
        {
            LengthUnit.Pixels => pixels,
            LengthUnit.Percent => percentBasisPixels == 0 || !double.IsFinite(percentBasisPixels)
                ? throw new ArgumentOutOfRangeException(nameof(percentBasisPixels), percentBasisPixels, "A non-zero percent basis is required.")
                : pixels / percentBasisPixels * 100.0,
            LengthUnit.Points => pixels / RequireDpi(dpi) * PointsPerInch,
            LengthUnit.Inches => pixels / RequireDpi(dpi),
            LengthUnit.Centimeters => pixels / RequireDpi(dpi) * CentimetersPerInch,
            LengthUnit.Millimeters => pixels / RequireDpi(dpi) * MillimetersPerInch,
            _ => throw new ArgumentOutOfRangeException(nameof(unit), unit, "Unknown length unit."),
        };

    /// <summary>Converts a length between two units (via pixels at <paramref name="dpi"/>).</summary>
    /// <param name="value">The length.</param>
    /// <param name="from">The unit of <paramref name="value"/>.</param>
    /// <param name="to">The target unit.</param>
    /// <param name="dpi">The resolution in pixels per inch.</param>
    /// <param name="percentBasisPixels">The pixel length equal to 100 %.</param>
    /// <returns>The converted length.</returns>
    public static double Convert(double value, LengthUnit from, LengthUnit to, double dpi, double percentBasisPixels = 0)
        => from == to ? value : FromPixels(ToPixels(value, from, dpi, percentBasisPixels), to, dpi, percentBasisPixels);

    /// <summary>Converts points (1/72 in) to pixels at <paramref name="dpi"/>.</summary>
    /// <param name="points">The length in points.</param>
    /// <param name="dpi">The resolution in pixels per inch.</param>
    /// <returns>The length in pixels.</returns>
    public static double PointsToPixels(double points, double dpi) => points * RequireDpi(dpi) / PointsPerInch;

    /// <summary>Converts pixels at <paramref name="dpi"/> to points (1/72 in).</summary>
    /// <param name="pixels">The length in pixels.</param>
    /// <param name="dpi">The resolution in pixels per inch.</param>
    /// <returns>The length in points.</returns>
    public static double PixelsToPoints(double pixels, double dpi) => pixels * PointsPerInch / RequireDpi(dpi);

    /// <summary>Converts a length in any physical unit to inches.</summary>
    /// <param name="value">The length.</param>
    /// <param name="unit">A physical unit (points, inches, centimetres, millimetres).</param>
    /// <returns>The length in inches.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="unit"/> is not a physical unit.</exception>
    public static double ToInches(double value, LengthUnit unit)
        => unit switch
        {
            LengthUnit.Points => value / PointsPerInch,
            LengthUnit.Inches => value,
            LengthUnit.Centimeters => value / CentimetersPerInch,
            LengthUnit.Millimeters => value / MillimetersPerInch,
            _ => throw new ArgumentOutOfRangeException(nameof(unit), unit, "Only physical units convert to inches without a resolution."),
        };

    /// <summary>Converts a length in inches to a physical unit.</summary>
    /// <param name="inches">The length in inches.</param>
    /// <param name="unit">A physical unit (points, inches, centimetres, millimetres).</param>
    /// <returns>The length in <paramref name="unit"/>.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="unit"/> is not a physical unit.</exception>
    public static double FromInches(double inches, LengthUnit unit)
        => unit switch
        {
            LengthUnit.Points => inches * PointsPerInch,
            LengthUnit.Inches => inches,
            LengthUnit.Centimeters => inches * CentimetersPerInch,
            LengthUnit.Millimeters => inches * MillimetersPerInch,
            _ => throw new ArgumentOutOfRangeException(nameof(unit), unit, "Only physical units convert from inches without a resolution."),
        };

    /// <summary>Returns <see langword="true"/> for units that measure physical length (points, inches, cm, mm).</summary>
    /// <param name="unit">The unit.</param>
    /// <returns>Whether the unit is physical.</returns>
    public static bool IsPhysical(this LengthUnit unit)
        => unit is LengthUnit.Points or LengthUnit.Inches or LengthUnit.Centimeters or LengthUnit.Millimeters;

    /// <summary>Returns the conventional short symbol of a unit (px, %, pt, in, cm, mm).</summary>
    /// <param name="unit">The unit.</param>
    /// <returns>The symbol.</returns>
    public static string GetSymbol(this LengthUnit unit)
        => unit switch
        {
            LengthUnit.Pixels => "px",
            LengthUnit.Percent => "%",
            LengthUnit.Points => "pt",
            LengthUnit.Inches => "in",
            LengthUnit.Centimeters => "cm",
            LengthUnit.Millimeters => "mm",
            _ => unit.ToString(),
        };

    private static double RequireDpi(double dpi)
        => dpi > 0 && double.IsFinite(dpi)
            ? dpi
            : throw new ArgumentOutOfRangeException(nameof(dpi), dpi, "Resolution must be a positive, finite number of pixels per inch.");
}
