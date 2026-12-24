using System.Globalization;

namespace PreviewClone.Core.Documents;

/// <summary>The metadata standard an entry belongs to (Inspector "More Info" groups).</summary>
public enum MetadataNamespace
{
    /// <summary>General file facts.</summary>
    General,

    /// <summary>EXIF.</summary>
    Exif,

    /// <summary>TIFF.</summary>
    Tiff,

    /// <summary>IPTC.</summary>
    Iptc,

    /// <summary>GPS.</summary>
    Gps,

    /// <summary>XMP.</summary>
    Xmp,

    /// <summary>PDF document information / security.</summary>
    Pdf,

    /// <summary>ICC profile.</summary>
    Icc,
}

/// <summary>One metadata key/value shown by the Inspector.</summary>
/// <param name="Namespace">The metadata standard.</param>
/// <param name="Key">The stable key (e.g. <c>Exif.FNumber</c>).</param>
/// <param name="DisplayName">The localized label.</param>
/// <param name="Value">The formatted value.</param>
/// <param name="IsEditable">Whether the Inspector may edit it.</param>
public sealed record MetadataEntry(MetadataNamespace Namespace, string Key, string DisplayName, string? Value, bool IsEditable);

/// <summary>A geographic position (WGS 84).</summary>
/// <param name="Latitude">Latitude in degrees, positive north, [-90, 90].</param>
/// <param name="Longitude">Longitude in degrees, positive east, [-180, 180].</param>
/// <param name="Altitude">Altitude in metres above sea level, if known.</param>
public readonly record struct GeoLocation(double Latitude, double Longitude, double? Altitude)
{
    /// <summary>Gets a value indicating whether the coordinates are finite and within range.</summary>
    public bool IsValid => double.IsFinite(Latitude) && double.IsFinite(Longitude)
        && Latitude is >= -90 and <= 90 && Longitude is >= -180 and <= 180;

    /// <inheritdoc />
    public override string ToString()
        => string.Create(CultureInfo.InvariantCulture, $"{Latitude:0.######}, {Longitude:0.######}")
           + (Altitude is { } alt ? string.Create(CultureInfo.InvariantCulture, $" ({alt:0.#} m)") : string.Empty);
}
