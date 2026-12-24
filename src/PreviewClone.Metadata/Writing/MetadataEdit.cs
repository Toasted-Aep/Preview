namespace PreviewClone.Metadata.Writing;

/// <summary>A metadata change applied by one write operation (exactly one of the three kinds).</summary>
internal abstract record MetadataEdit
{
    /// <summary>Gets a short description used in error messages.</summary>
    public abstract string Description { get; }
}

/// <summary>Removes every GPS tag (EXIF GPS IFD and XMP <c>exif:GPS*</c>).</summary>
internal sealed record RemoveLocationEdit : MetadataEdit
{
    /// <inheritdoc />
    public override string Description => "remove location information";
}

/// <summary>Replaces the keywords (XMP <c>dc:subject</c>, IPTC Keywords where supported).</summary>
/// <param name="Keywords">The new keywords (trimmed, distinct, non-empty).</param>
internal sealed record SetKeywordsEdit(IReadOnlyList<string> Keywords) : MetadataEdit
{
    /// <inheritdoc />
    public override string Description => "write keywords";
}

/// <summary>
/// Replaces or removes the accessibility alt text (XMP <c>Iptc4xmpCore:AltTextAccessibility</c>). The image description
/// (XMP <c>dc:description</c>, EXIF ImageDescription) follows it only where the flags say so; the service sets them with
/// <see cref="XmpAltText.ShouldMirrorDescription"/> so a real caption is never overwritten.
/// </summary>
/// <param name="AltText">The alt text, or <see langword="null"/> to remove it.</param>
/// <param name="UpdateDescription">Whether XMP <c>dc:description</c> is written (or removed) as well.</param>
/// <param name="UpdateExifDescription">Whether EXIF ImageDescription is written (or removed) as well.</param>
internal sealed record SetAltTextEdit(string? AltText, bool UpdateDescription = true, bool UpdateExifDescription = true) : MetadataEdit
{
    /// <inheritdoc />
    public override string Description => "write the alt text";
}

/// <summary>Well-known XMP GPS property names in the EXIF schema (removed by Remove Location Info).</summary>
internal static class XmpGpsProperties
{
    /// <summary>Gets the local names (without the <c>exif:</c> prefix).</summary>
    public static IReadOnlyList<string> Names { get; } =
    [
        "GPSVersionID", "GPSLatitude", "GPSLongitude", "GPSAltitudeRef", "GPSAltitude", "GPSTimeStamp",
        "GPSSatellites", "GPSStatus", "GPSMeasureMode", "GPSDOP", "GPSSpeedRef", "GPSSpeed", "GPSTrackRef",
        "GPSTrack", "GPSImgDirectionRef", "GPSImgDirection", "GPSMapDatum", "GPSDestLatitude", "GPSDestLongitude",
        "GPSDestBearingRef", "GPSDestBearing", "GPSDestDistanceRef", "GPSDestDistance", "GPSProcessingMethod",
        "GPSAreaInformation", "GPSDifferential", "GPSHPositioningError",
    ];
}
