namespace PreviewClone.Core.Documents;

/// <summary>
/// Picture data that a file holds and that an open image document does not: the document shows the finished picture, and saving
/// it over the file would remove the rest for good (see <see cref="PreviewClone.Core.Versioning.ProtectedFilePolicy"/>).
/// </summary>
[Flags]
public enum FileOnlyContent
{
    /// <summary>The document holds everything that makes up the picture.</summary>
    None = 0,

    /// <summary>Layers, with their masks, texts and effects (Photoshop files, also inside TIFF).</summary>
    Layers = 1 << 0,

    /// <summary>Channels besides colour and transparency: saved selections, spot colours, depth, render passes.</summary>
    ExtraChannels = 1 << 1,

    /// <summary>More pictures than the document has frames: other sizes, mip levels, parts, a second view, a depth map.</summary>
    ExtraPictures = 1 << 2,

    /// <summary>The frames of an animation that opens as a still picture (animated PNG).</summary>
    Animation = 1 << 3,

    /// <summary>A video next to the picture (motion photo).</summary>
    Video = 1 << 4,

    /// <summary>The position on the map (GeoTIFF), which no longer fits once the picture is turned or cropped.</summary>
    MapPosition = 1 << 5,

    /// <summary>Colours for printing (CMYK, spot inks) or Lab colours, which the document holds converted to RGB.</summary>
    PrintColors = 1 << 6,

    /// <summary>Values with 32 bits per channel, of which a save keeps 16.</summary>
    FinerValues = 1 << 7,
}
