namespace PreviewClone.Core.Coordinates;

/// <summary>The document coordinate space a mapper converts to and from.</summary>
public enum CoordinateSpaceKind
{
    /// <summary>PDF user space: bottom-left origin, y-up, 72 points per inch, offset by the effective page box.</summary>
    PdfPagePoints,

    /// <summary>Image pixels: top-left origin, y-down, EXIF-normalised physical pixels.</summary>
    ImagePixels,

    /// <summary>3D stage space: right-handed, metres, projected through the active camera.</summary>
    SceneWorldMeters,
}
