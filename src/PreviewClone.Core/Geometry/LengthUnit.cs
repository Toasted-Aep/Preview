namespace PreviewClone.Core.Geometry;

/// <summary>A length unit offered by Adjust Size, crop telemetry and export dialogs.</summary>
public enum LengthUnit
{
    /// <summary>Device pixels.</summary>
    Pixels,

    /// <summary>Percent of a reference length (the source dimension).</summary>
    Percent,

    /// <summary>Typographic points (1/72 inch).</summary>
    Points,

    /// <summary>Inches.</summary>
    Inches,

    /// <summary>Centimetres.</summary>
    Centimeters,

    /// <summary>Millimetres.</summary>
    Millimeters,
}
