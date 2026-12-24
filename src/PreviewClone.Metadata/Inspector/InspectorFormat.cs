using System.Globalization;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Metadata.Inspector;

/// <summary>Formatting helpers shared by the metadata reader and the Inspector section providers (invariant culture).</summary>
public static class InspectorFormat
{
    private static readonly string[] SizeUnits = ["bytes", "KB", "MB", "GB", "TB"];

    /// <summary>Formats a byte count the way Preview does ("1.2 MB (1,234,567 bytes)"; decimal units).</summary>
    /// <param name="bytes">The size in bytes.</param>
    /// <returns>The formatted size.</returns>
    public static string FileSize(long bytes)
    {
        if (bytes < 1000)
        {
            return bytes == 1 ? "1 byte" : string.Create(CultureInfo.InvariantCulture, $"{Math.Max(0, bytes)} bytes");
        }

        double value = bytes;
        var unit = 0;
        while (value >= 1000 && unit < SizeUnits.Length - 1)
        {
            value /= 1000;
            unit++;
        }

        return string.Create(CultureInfo.InvariantCulture, $"{value:0.#} {SizeUnits[unit]} ({bytes:N0} bytes)");
    }

    /// <summary>Formats a resolution ("72 dpi" or "300 × 150 dpi").</summary>
    /// <param name="dpiX">Horizontal resolution.</param>
    /// <param name="dpiY">Vertical resolution.</param>
    /// <returns>The formatted resolution.</returns>
    public static string Dpi(double dpiX, double dpiY)
        => Math.Abs(dpiX - dpiY) < 0.01
            ? string.Create(CultureInfo.InvariantCulture, $"{dpiX:0.##} dpi")
            : string.Create(CultureInfo.InvariantCulture, $"{dpiX:0.##} × {dpiY:0.##} dpi");

    /// <summary>Formats a length in a unit with its symbol ("12.7 mm", "300 px").</summary>
    /// <param name="value">The value.</param>
    /// <param name="unit">The unit.</param>
    /// <returns>The formatted length.</returns>
    public static string Length(double value, LengthUnit unit)
    {
        var format = unit switch
        {
            LengthUnit.Pixels => "0",
            LengthUnit.Points => "0.#",
            LengthUnit.Inches => "0.###",
            _ => "0.##",
        };
        return value.ToString(format, CultureInfo.InvariantCulture) + " " + unit.GetSymbol();
    }

    /// <summary>Formats a page size in points and inches ("612 × 792 pt (8.5 × 11 in)").</summary>
    /// <param name="sizePoints">The size in PDF points.</param>
    /// <returns>The formatted size.</returns>
    public static string PageSize(SizeD sizePoints)
        => string.Create(
            CultureInfo.InvariantCulture,
            $"{sizePoints.Width:0.#} × {sizePoints.Height:0.#} pt ({sizePoints.Width / UnitConverter.PointsPerInch:0.##} × {sizePoints.Height / UnitConverter.PointsPerInch:0.##} in)");

    /// <summary>Formats a boolean as "Yes"/"No".</summary>
    /// <param name="value">The value.</param>
    /// <returns>"Yes" or "No".</returns>
    public static string YesNo(bool value) => value ? "Yes" : "No";
}
