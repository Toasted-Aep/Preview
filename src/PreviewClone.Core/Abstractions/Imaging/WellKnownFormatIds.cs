namespace PreviewClone.Core.Abstractions.Imaging;

/// <summary>
/// The only format identifiers any layer may use (codec registry, export catalog, alpha guardrail, preferences).
/// </summary>
public static class WellKnownFormatIds
{
    /// <summary>JPEG.</summary>
    public const string Jpeg = "jpeg";

    /// <summary>PNG.</summary>
    public const string Png = "png";

    /// <summary>TIFF.</summary>
    public const string Tiff = "tiff";

    /// <summary>GIF.</summary>
    public const string Gif = "gif";

    /// <summary>BMP.</summary>
    public const string Bmp = "bmp";

    /// <summary>ICO.</summary>
    public const string Ico = "ico";

    /// <summary>HEIC / HEIF.</summary>
    public const string Heic = "heic";

    /// <summary>WebP.</summary>
    public const string WebP = "webp";

    /// <summary>JPEG 2000.</summary>
    public const string Jpeg2000 = "jpeg2000";

    /// <summary>OpenEXR.</summary>
    public const string OpenExr = "openexr";

    /// <summary>Radiance HDR.</summary>
    public const string RadianceHdr = "hdr";

    /// <summary>Photoshop PSD.</summary>
    public const string Psd = "psd";

    /// <summary>Truevision TGA.</summary>
    public const string Tga = "tga";

    /// <summary>JPEG XR.</summary>
    public const string JpegXr = "jpegxr";

    /// <summary>DirectDraw Surface.</summary>
    public const string Dds = "dds";

    /// <summary>Camera RAW (any vendor).</summary>
    public const string Raw = "raw";

    /// <summary>PDF (export target).</summary>
    public const string Pdf = "pdf";

    /// <summary>Gets every identifier.</summary>
    public static IReadOnlyList<string> All { get; } =
        [Jpeg, Png, Tiff, Gif, Bmp, Ico, Heic, WebP, Jpeg2000, OpenExr, RadianceHdr, Psd, Tga, JpegXr, Dds, Raw, Pdf];

    /// <summary>Returns whether <paramref name="formatId"/> is one of the well-known identifiers (ordinal, case-sensitive).</summary>
    /// <param name="formatId">The identifier.</param>
    /// <returns>Whether it is well known.</returns>
    public static bool IsWellKnown(string? formatId) => formatId is not null && All.Contains(formatId, StringComparer.Ordinal);

    /// <summary>
    /// Returns whether the format can store an alpha channel (used when no codec registry is available). JPEG, BMP,
    /// Radiance HDR, RAW and PDF are treated as opaque.
    /// </summary>
    /// <param name="formatId">The identifier.</param>
    /// <returns>Whether the format supports alpha; <see langword="false"/> for unknown identifiers.</returns>
    public static bool SupportsAlphaByDefault(string? formatId)
        => formatId is Png or Tiff or Gif or Ico or Heic or WebP or Jpeg2000 or OpenExr or Psd or Tga or JpegXr or Dds;
}
