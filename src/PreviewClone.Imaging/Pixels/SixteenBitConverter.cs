using System.Runtime.InteropServices;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;

namespace PreviewClone.Imaging.Pixels;

/// <summary>
/// Converts between the 8-bit and 16-bit integer formats directly in their shared sRGB encoding, so widening and narrowing
/// are exact roundings and never pass through linear light.
/// </summary>
internal static class SixteenBitConverter
{
    /// <summary>Returns whether <see cref="Convert"/> handles the pair without going through linear light.</summary>
    /// <param name="from">The source format.</param>
    /// <param name="to">The target format.</param>
    /// <returns>Whether the conversion is direct. Colour to gray is not: it needs the luminance.</returns>
    public static bool CanConvert(PixelFormatKind from, PixelFormatKind to)
        => (from.IsInteger16() || to.IsInteger16())
            && !from.IsFloatingPoint() && !to.IsFloatingPoint()
            && (to.HasAlphaChannel() || !from.HasAlphaChannel());

    /// <summary>
    /// Allocates a 16-bit frame, or returns <see langword="null"/> when it is over <see cref="ImageBufferLimit"/> or the memory
    /// for it is not free: the caller then decodes the picture with 8 bits.
    /// </summary>
    /// <param name="width">The width in pixels.</param>
    /// <param name="height">The height in pixels.</param>
    /// <param name="format">The 16-bit format.</param>
    /// <param name="dpiX">The horizontal resolution.</param>
    /// <param name="dpiY">The vertical resolution.</param>
    /// <returns>The frame, or <see langword="null"/>.</returns>
    public static ImageFrameBuffer? TryCreateFrame(int width, int height, PixelFormatKind format, double dpiX, double dpiY)
    {
        if (!ImageBufferLimit.Fits(width, height, format))
        {
            return null;
        }

        try
        {
            return ImageFrameBuffer.Create(width, height, format, dpiX, dpiY);
        }
        catch (ImageTooLargeException)
        {
            return null;
        }
    }

    /// <summary>Converts a frame; the pair must satisfy <see cref="CanConvert"/>.</summary>
    /// <param name="source">The source frame.</param>
    /// <param name="result">The target frame, same size.</param>
    public static void Convert(ImageFrameBuffer source, ImageFrameBuffer result)
        => Parallel.For(
            0,
            source.Height,
            () => new ushort[source.Width * 4],
            (y, _, row) =>
            {
                Read(source.Format, source.GetRowReadOnly(y), row);
                Write(result.Format, row, result.GetRow(y));
                return row;
            },
            _ => { });

    /// <summary>Returns whether every pixel is opaque and has equal red, green and blue, so the frame can be stored as gray.</summary>
    /// <param name="frame">The frame (integer formats; float frames return <see langword="false"/>).</param>
    /// <returns>Whether the frame is gray.</returns>
    public static bool IsOpaqueGray(ImageFrameBuffer frame) => IsGray(frame, mustBeOpaque: true);

    /// <summary>Returns whether every pixel has equal red, green and blue, also where the frame is transparent.</summary>
    /// <param name="frame">The frame (integer formats; float frames return <see langword="false"/>).</param>
    /// <param name="mustBeOpaque">Whether a pixel that is not opaque makes the answer <see langword="false"/>.</param>
    /// <returns>Whether the frame is gray.</returns>
    public static bool IsGray(ImageFrameBuffer frame, bool mustBeOpaque)
    {
        if (!frame.Format.HasAlphaChannel())
        {
            return true;
        }

        if (frame.Format.IsFloatingPoint())
        {
            return false;
        }

        var wide = frame.Format.IsInteger16();
        for (var y = 0; y < frame.Height; y++)
        {
            if (!(wide
                ? IsGrayRow(MemoryMarshal.Cast<byte, ushort>(frame.GetRowReadOnly(y)), mustBeOpaque, ushort.MaxValue)
                : IsGrayRow(frame.GetRowReadOnly(y), mustBeOpaque, byte.MaxValue)))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Returns the gray channel of a frame that satisfies <see cref="IsOpaqueGray"/>, at the frame's own depth.</summary>
    /// <param name="frame">The frame.</param>
    /// <returns>A <see cref="PixelFormatKind.Gray8"/> or <see cref="PixelFormatKind.Gray16"/> frame.</returns>
    public static ImageFrameBuffer ToGray(ImageFrameBuffer frame)
    {
        if (!frame.Format.HasAlphaChannel())
        {
            return frame;
        }

        var wide = frame.Format.IsInteger16();
        var result = ImageFrameBuffer.Create(frame.Width, frame.Height, wide ? PixelFormatKind.Gray16 : PixelFormatKind.Gray8, frame.DpiX, frame.DpiY);
        result.FrameDelay = frame.FrameDelay;
        for (var y = 0; y < frame.Height; y++)
        {
            if (wide)
            {
                TakeFirst(MemoryMarshal.Cast<byte, ushort>(frame.GetRowReadOnly(y)), MemoryMarshal.Cast<byte, ushort>(result.GetRow(y)));
            }
            else
            {
                TakeFirst(frame.GetRowReadOnly(y), result.GetRow(y));
            }
        }

        return result;
    }

    private static bool IsGrayRow<T>(ReadOnlySpan<T> row, bool mustBeOpaque, T opaque)
        where T : unmanaged, IEquatable<T>
    {
        for (var p = 0; p < row.Length; p += 4)
        {
            if ((mustBeOpaque && !row[p + 3].Equals(opaque)) || !row[p].Equals(row[p + 1]) || !row[p].Equals(row[p + 2]))
            {
                return false;
            }
        }

        return true;
    }

    private static void TakeFirst<T>(ReadOnlySpan<T> pixels, Span<T> gray)
    {
        for (var x = 0; x < gray.Length; x++)
        {
            gray[x] = pixels[x * 4];
        }
    }

    /// <summary>Reads a row as straight 16-bit R, G, B, A.</summary>
    private static void Read(PixelFormatKind format, ReadOnlySpan<byte> row, Span<ushort> rgba)
    {
        switch (format)
        {
            case PixelFormatKind.Rgba16Straight:
                MemoryMarshal.Cast<byte, ushort>(row)[..rgba.Length].CopyTo(rgba);
                break;

            case PixelFormatKind.Gray16:
                var gray = MemoryMarshal.Cast<byte, ushort>(row);
                for (var p = 0; p < rgba.Length; p += 4)
                {
                    rgba[p] = rgba[p + 1] = rgba[p + 2] = gray[p / 4];
                    rgba[p + 3] = ushort.MaxValue;
                }

                break;

            case PixelFormatKind.Gray8:
                for (var p = 0; p < rgba.Length; p += 4)
                {
                    rgba[p] = rgba[p + 1] = rgba[p + 2] = SixteenBitPixels.FromByte(row[p / 4]);
                    rgba[p + 3] = ushort.MaxValue;
                }

                break;

            default:
                var premultiplied = format == PixelFormatKind.Bgra8Premultiplied;
                for (var p = 0; p < rgba.Length; p += 4)
                {
                    int a = row[p + 3];
                    if (premultiplied && a is > 0 and < 255)
                    {
                        rgba[p] = Unpremultiply(row[p + 2], a);
                        rgba[p + 1] = Unpremultiply(row[p + 1], a);
                        rgba[p + 2] = Unpremultiply(row[p], a);
                    }
                    else
                    {
                        rgba[p] = SixteenBitPixels.FromByte(row[p + 2]);
                        rgba[p + 1] = SixteenBitPixels.FromByte(row[p + 1]);
                        rgba[p + 2] = SixteenBitPixels.FromByte(row[p]);
                    }

                    rgba[p + 3] = SixteenBitPixels.FromByte((byte)a);
                }

                break;
        }
    }

    private static void Write(PixelFormatKind format, ReadOnlySpan<ushort> rgba, Span<byte> row)
    {
        switch (format)
        {
            case PixelFormatKind.Rgba16Straight:
                rgba.CopyTo(MemoryMarshal.Cast<byte, ushort>(row));
                break;

            case PixelFormatKind.Gray16:
                TakeFirst(rgba, MemoryMarshal.Cast<byte, ushort>(row));
                break;

            case PixelFormatKind.Gray8:
                for (var x = 0; x < row.Length; x++)
                {
                    row[x] = SixteenBitPixels.ToByte(rgba[x * 4]);
                }

                break;

            case PixelFormatKind.Bgra8Straight:
                SixteenBitPixels.NarrowStraightRow(MemoryMarshal.AsBytes(rgba), row);
                break;

            default:
                SixteenBitPixels.NarrowRow(MemoryMarshal.AsBytes(rgba), row);
                break;
        }
    }

    private static ushort Unpremultiply(byte value, int alpha) => (ushort)Math.Min(65535, ((value * 65535) + (alpha / 2)) / alpha);
}
