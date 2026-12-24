namespace PreviewClone.Core.Documents;

/// <summary>
/// What a document supports. Set by the engine that opened it; drives toolbar enable/dim state (e.g. Remove
/// Background is dimmed when <see cref="RemoveBackground"/> is absent).
/// </summary>
[Flags]
public enum DocumentCapabilities
{
    /// <summary>No capabilities.</summary>
    None = 0,

    /// <summary>The document has several pages (PDF).</summary>
    MultiPage = 1 << 0,

    /// <summary>The document has several frames (GIF, multi-page TIFF).</summary>
    MultiFrame = 1 << 1,

    /// <summary>Pages or pixels can be rotated in 90° steps.</summary>
    Rotate = 1 << 2,

    /// <summary>Pixels can be flipped horizontally/vertically.</summary>
    Flip = 1 << 3,

    /// <summary>The document can be cropped (destructive pixel crop or PDF CropBox).</summary>
    Crop = 1 << 4,

    /// <summary>The image can be resized (Adjust Size).</summary>
    Resize = 1 << 5,

    /// <summary>Adjust Color is available.</summary>
    AdjustColor = 1 << 6,

    /// <summary>Vector markup is available.</summary>
    Markup = 1 << 7,

    /// <summary>Form fields can be filled.</summary>
    FormFill = 1 << 8,

    /// <summary>Text highlight/underline/strike-out is available.</summary>
    Highlight = 1 << 9,

    /// <summary>Full-text search is available.</summary>
    TextSearch = 1 << 10,

    /// <summary>Text can be selected and copied.</summary>
    TextSelection = 1 << 11,

    /// <summary>Remove Background / Copy Subject is available (Milestone 3).</summary>
    RemoveBackground = 1 << 12,

    /// <summary>Redaction can be staged.</summary>
    Redact = 1 << 13,

    /// <summary>The document can be encrypted.</summary>
    Encrypt = 1 << 14,

    /// <summary>The content is HDR (extended range).</summary>
    Hdr = 1 << 15,

    /// <summary>The document is a 3D scene.</summary>
    Scene3D = 1 << 16,
}

/// <summary>Helpers for <see cref="DocumentCapabilities"/>.</summary>
public static class DocumentCapabilitiesExtensions
{
    /// <summary>Returns <see langword="true"/> when every flag of <paramref name="required"/> is present.</summary>
    /// <param name="capabilities">The available capabilities.</param>
    /// <param name="required">The required capabilities.</param>
    /// <returns>Whether all required capabilities are present.</returns>
    public static bool HasAll(this DocumentCapabilities capabilities, DocumentCapabilities required)
        => (capabilities & required) == required;

    /// <summary>Returns <see langword="true"/> when at least one flag of <paramref name="any"/> is present.</summary>
    /// <param name="capabilities">The available capabilities.</param>
    /// <param name="any">The capabilities to look for.</param>
    /// <returns>Whether any of the capabilities is present.</returns>
    public static bool HasAny(this DocumentCapabilities capabilities, DocumentCapabilities any)
        => (capabilities & any) != 0;
}
