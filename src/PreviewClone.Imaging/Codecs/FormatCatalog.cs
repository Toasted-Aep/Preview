using PreviewClone.Core.Abstractions.Imaging;

namespace PreviewClone.Imaging.Codecs;

/// <summary>Which back end decodes or encodes a format.</summary>
internal enum CodecBackend
{
    /// <summary>No back end is available.</summary>
    None,

    /// <summary>Windows Imaging Component (system and Store codecs).</summary>
    Wic,

    /// <summary>Magick.NET (Q16 HDRI, bundled delegates).</summary>
    Magick,
}

/// <summary>
/// The static description of every image format the engine knows (keyed by <see cref="WellKnownFormatIds"/>) and the
/// preferred back end per direction. <see cref="ImageCodecRegistry"/> narrows these by probing which WIC codecs exist.
/// PDF is not an image format here; the Export layer owns it.
/// </summary>
internal static class FormatCatalog
{
    /// <summary>Camera RAW extensions (decode only, through LibRaw inside Magick.NET).</summary>
    public static readonly string[] RawExtensions =
    [
        ".dng", ".cr2", ".cr3", ".crw", ".nef", ".nrw", ".arw", ".srf", ".sr2", ".orf", ".rw2", ".raf", ".pef", ".srw",
        ".raw", ".rwl", ".3fr", ".erf", ".kdc", ".dcr", ".mrw", ".mos", ".x3f", ".iiq",
    ];

    /// <summary>Gets the base descriptors (before WIC probing), standard tier first.</summary>
    public static IReadOnlyList<ImageFormatDescriptor> BaseDescriptors { get; } =
    [
        new(WellKnownFormatIds.Jpeg, "JPEG", [".jpg", ".jpeg", ".jpe", ".jfif"], CodecTier.Standard, true, true, false, true, false, [8], false),
        new(WellKnownFormatIds.Png, "PNG", [".png"], CodecTier.Standard, true, true, true, false, false, [8, 16], false),
        new(WellKnownFormatIds.Tiff, "TIFF", [".tiff", ".tif"], CodecTier.Standard, true, true, true, false, true, [8, 16], true),
        new(WellKnownFormatIds.Heic, "HEIF", [".heic", ".heif", ".hif", ".avif"], CodecTier.Standard, true, true, true, true, false, [8], false),
        new(WellKnownFormatIds.WebP, "WebP", [".webp"], CodecTier.Standard, true, true, true, true, true, [8], false),
        new(WellKnownFormatIds.Jpeg2000, "JPEG 2000", [".jp2", ".j2k", ".j2c", ".jpf", ".jpx"], CodecTier.Standard, true, true, true, true, false, [8, 16], false),
        new(WellKnownFormatIds.OpenExr, "OpenEXR", [".exr"], CodecTier.Standard, true, true, true, false, false, [16], true), // Magick writes half-float RGBA
        new(WellKnownFormatIds.Gif, "GIF", [".gif"], CodecTier.Extended, true, true, true, false, true, [8], false),
        new(WellKnownFormatIds.Ico, "Windows Icon", [".ico", ".cur"], CodecTier.Extended, true, true, true, false, true, [8], false),
        new(WellKnownFormatIds.Bmp, "BMP", [".bmp", ".dib"], CodecTier.Extended, true, true, false, false, false, [8], false),
        new(WellKnownFormatIds.Psd, "Photoshop", [".psd"], CodecTier.Extended, true, true, true, false, false, [8, 16], false),
        new(WellKnownFormatIds.Tga, "TGA", [".tga", ".icb", ".vda", ".vst"], CodecTier.Extended, true, true, true, false, false, [8], false),
        new(WellKnownFormatIds.RadianceHdr, "Radiance HDR", [".hdr", ".rgbe"], CodecTier.Extended, true, true, false, false, false, [32], true),
        new(WellKnownFormatIds.JpegXr, "JPEG XR", [".jxr", ".wdp", ".hdp"], CodecTier.Extended, true, true, true, true, false, [8, 16, 32], true),
        new(WellKnownFormatIds.Dds, "DirectDraw Surface", [".dds"], CodecTier.Extended, true, true, true, false, false, [8], false),
        new(WellKnownFormatIds.Raw, "Camera RAW", RawExtensions, CodecTier.Extended, true, false, false, false, false, [16], false),
    ];

    /// <summary>Gets the WIC container format used for <paramref name="formatId"/>, if WIC knows the format.</summary>
    /// <param name="formatId">A <see cref="WellKnownFormatIds"/> value.</param>
    /// <returns>The container GUID, or <see langword="null"/>.</returns>
    public static Guid? GetWicContainer(string formatId) => formatId switch
    {
        WellKnownFormatIds.Jpeg => Vortice.WIC.ContainerFormatGuids.Jpeg,
        WellKnownFormatIds.Png => Vortice.WIC.ContainerFormatGuids.Png,
        WellKnownFormatIds.Tiff => Vortice.WIC.ContainerFormatGuids.Tiff,
        WellKnownFormatIds.Bmp => Vortice.WIC.ContainerFormatGuids.Bmp,
        WellKnownFormatIds.Ico => Vortice.WIC.ContainerFormatGuids.Ico,
        WellKnownFormatIds.Gif => Vortice.WIC.ContainerFormatGuids.Gif,
        WellKnownFormatIds.Heic => Vortice.WIC.ContainerFormatGuids.Heif,
        WellKnownFormatIds.WebP => Vortice.WIC.ContainerFormatGuids.Webp,
        WellKnownFormatIds.JpegXr => Vortice.WIC.ContainerFormatGuids.Wmp,
        WellKnownFormatIds.Dds => Vortice.WIC.ContainerFormatGuids.Dds,
        _ => null,
    };

    /// <summary>Returns whether WIC is the preferred decoder (Magick.NET remains the fallback).</summary>
    /// <param name="formatId">The format.</param>
    /// <returns>Whether to try WIC first.</returns>
    public static bool PrefersWicDecode(string formatId)
        => formatId is WellKnownFormatIds.Jpeg or WellKnownFormatIds.Png or WellKnownFormatIds.Tiff or WellKnownFormatIds.Bmp
            or WellKnownFormatIds.Ico or WellKnownFormatIds.Heic or WellKnownFormatIds.WebP or WellKnownFormatIds.JpegXr
            or WellKnownFormatIds.Dds;

    /// <summary>Returns whether WIC is the preferred encoder (Magick.NET remains the fallback).</summary>
    /// <param name="formatId">The format.</param>
    /// <returns>Whether to try WIC first.</returns>
    public static bool PrefersWicEncode(string formatId)
        => formatId is WellKnownFormatIds.Jpeg or WellKnownFormatIds.Png or WellKnownFormatIds.Tiff or WellKnownFormatIds.Bmp
            or WellKnownFormatIds.Heic or WellKnownFormatIds.JpegXr;

    /// <summary>Returns whether Magick.NET can decode the format with the bundled delegates.</summary>
    /// <param name="formatId">The format.</param>
    /// <returns>Whether Magick.NET is usable for decoding.</returns>
    public static bool MagickCanDecode(string formatId) => formatId is not WellKnownFormatIds.JpegXr;

    /// <summary>Returns whether Magick.NET can encode the format with the bundled delegates.</summary>
    /// <param name="formatId">The format.</param>
    /// <returns>Whether Magick.NET is usable for encoding.</returns>
    public static bool MagickCanEncode(string formatId) => formatId is not (WellKnownFormatIds.JpegXr or WellKnownFormatIds.Raw);

    /// <summary>
    /// Returns whether the decoder already applies the stored orientation itself (HEIF <c>irot</c>/<c>imir</c> through
    /// libheif or the WIC HEIF codec; LibRaw's flip for camera RAW), so the engine must not rotate again.
    /// </summary>
    /// <param name="formatId">The format.</param>
    /// <returns>Whether pixels arrive upright.</returns>
    public static bool DecoderAppliesOrientation(string formatId) => formatId is WellKnownFormatIds.Heic or WellKnownFormatIds.Raw;

    /// <summary>Returns whether the container can carry an EXIF orientation tag that viewers must honour.</summary>
    /// <param name="formatId">The format.</param>
    /// <returns>Whether orientation applies.</returns>
    public static bool CarriesExifOrientation(string formatId)
        => formatId is WellKnownFormatIds.Jpeg or WellKnownFormatIds.Png or WellKnownFormatIds.Tiff or WellKnownFormatIds.WebP
            or WellKnownFormatIds.Heic or WellKnownFormatIds.Raw or WellKnownFormatIds.JpegXr or WellKnownFormatIds.Psd
            or WellKnownFormatIds.Jpeg2000;
}
