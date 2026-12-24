namespace PreviewClone.Core.Documents;

/// <summary>The memory layout of pixels in an <see cref="ImageFrameBuffer"/>.</summary>
public enum PixelFormatKind
{
    /// <summary>8-bit B, G, R, A with colour premultiplied by alpha (D2D/D3D/PDFium native layout).</summary>
    Bgra8Premultiplied,

    /// <summary>8-bit B, G, R, A with straight (unassociated) alpha.</summary>
    Bgra8Straight,

    /// <summary>16-bit float R, G, B, A, linear scRGB (HDR working format), premultiplied alpha.</summary>
    Rgba16Float,

    /// <summary>32-bit float R, G, B, A, linear scRGB, premultiplied alpha.</summary>
    Rgba32Float,

    /// <summary>8-bit single-channel gray (masks, bilevel scans).</summary>
    Gray8,

    /// <summary>
    /// 16-bit unsigned integer R, G, B, A with straight alpha (16-bit PNG and TIFF). Encoded like the 8-bit formats (sRGB curve,
    /// 65535 = SDR white): not linear, never HDR. Straight, because premultiplying would discard precision.
    /// </summary>
    Rgba16Straight,

    /// <summary>16-bit unsigned integer single-channel gray (16-bit scans), encoded like <see cref="Gray8"/>.</summary>
    Gray16,
}

/// <summary>Helpers for <see cref="PixelFormatKind"/>.</summary>
public static class PixelFormatKindExtensions
{
    /// <summary>Returns the number of bytes one pixel occupies.</summary>
    /// <param name="format">The pixel format.</param>
    /// <returns>The bytes per pixel.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The format is unknown.</exception>
    public static int BytesPerPixel(this PixelFormatKind format)
        => format switch
        {
            PixelFormatKind.Bgra8Premultiplied => 4,
            PixelFormatKind.Bgra8Straight => 4,
            PixelFormatKind.Rgba16Float => 8,
            PixelFormatKind.Rgba32Float => 16,
            PixelFormatKind.Gray8 => 1,
            PixelFormatKind.Rgba16Straight => 8,
            PixelFormatKind.Gray16 => 2,
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unknown pixel format."),
        };

    /// <summary>Returns <see langword="true"/> when the format carries an alpha channel.</summary>
    /// <param name="format">The pixel format.</param>
    /// <returns>Whether the format has alpha.</returns>
    public static bool HasAlphaChannel(this PixelFormatKind format) => format is not (PixelFormatKind.Gray8 or PixelFormatKind.Gray16);

    /// <summary>Returns <see langword="true"/> when colour is stored premultiplied by alpha.</summary>
    /// <param name="format">The pixel format.</param>
    /// <returns>Whether the format is premultiplied.</returns>
    public static bool IsPremultiplied(this PixelFormatKind format)
        => format is PixelFormatKind.Bgra8Premultiplied or PixelFormatKind.Rgba16Float or PixelFormatKind.Rgba32Float;

    /// <summary>Returns <see langword="true"/> for floating-point (extended-range, linear) formats.</summary>
    /// <param name="format">The pixel format.</param>
    /// <returns>Whether the format is floating point.</returns>
    public static bool IsFloatingPoint(this PixelFormatKind format)
        => format is PixelFormatKind.Rgba16Float or PixelFormatKind.Rgba32Float;

    /// <summary>
    /// Returns <see langword="true"/> for 16-bit integer formats: encoded like the 8-bit formats, but with 65536 levels
    /// (see <see cref="PreviewClone.Core.Color.SixteenBitPixels"/>).
    /// </summary>
    /// <param name="format">The pixel format.</param>
    /// <returns>Whether the format holds 16-bit integers.</returns>
    public static bool IsInteger16(this PixelFormatKind format)
        => format is PixelFormatKind.Rgba16Straight or PixelFormatKind.Gray16;

    /// <summary>Returns the number of bits per colour channel (8, 16 or 32).</summary>
    /// <param name="format">The pixel format.</param>
    /// <returns>The bits per channel.</returns>
    public static int BitsPerChannel(this PixelFormatKind format)
        => format switch
        {
            PixelFormatKind.Rgba16Float or PixelFormatKind.Rgba16Straight or PixelFormatKind.Gray16 => 16,
            PixelFormatKind.Rgba32Float => 32,
            _ => 8,
        };
}
