using System.Runtime.InteropServices;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;

namespace PreviewClone.Vision.Imaging;

/// <summary>
/// Converts <see cref="ImageFrameBuffer"/> pixels (any <see cref="PixelFormatKind"/>) into the compact layouts the vision
/// algorithms work on: interleaved 8-bit sRGB RGB, 8-bit luma and tightly packed BGRA8. Premultiplied colour is
/// un-premultiplied; linear scRGB float formats are clamped to [0, 1] and encoded with the sRGB transfer curve.
/// </summary>
internal static class PixelConverter
{
    private const int LinearLutSize = 4096;
    private static readonly byte[] LinearToSrgbLut = BuildLinearToSrgbLut();

    /// <summary>Returns interleaved 8-bit sRGB R, G, B (3 bytes per pixel, row-major, no padding).</summary>
    /// <param name="image">The image.</param>
    /// <returns>The RGB bytes (<c>Width × Height × 3</c>).</returns>
    public static byte[] ToRgb24(ImageFrameBuffer image)
    {
        ArgumentNullException.ThrowIfNull(image);
        var w = image.Width;
        var h = image.Height;
        var rgb = new byte[checked((long)w * h * 3)];
        Parallel.For(0, h, y =>
        {
            var src = image.GetRowReadOnly(y);
            var dst = rgb.AsSpan(y * w * 3, w * 3);
            ConvertRowToRgb(image.Format, src, dst, w);
        });
        return rgb;
    }

    /// <summary>Returns 8-bit luma (Rec. 601 weights on sRGB values), row-major without padding.</summary>
    /// <param name="image">The image.</param>
    /// <returns>The gray bytes (<c>Width × Height</c>).</returns>
    public static byte[] ToGray8(ImageFrameBuffer image)
    {
        ArgumentNullException.ThrowIfNull(image);
        var w = image.Width;
        var h = image.Height;
        var gray = new byte[checked((long)w * h)];
        if (image.Format == PixelFormatKind.Gray8)
        {
            for (var y = 0; y < h; y++)
            {
                image.GetRowReadOnly(y)[..w].CopyTo(gray.AsSpan(y * w, w));
            }

            return gray;
        }

        Parallel.For(0, h, () => new byte[w * 3], (y, _, row) =>
        {
            ConvertRowToRgb(image.Format, image.GetRowReadOnly(y), row, w);
            var dst = gray.AsSpan(y * w, w);
            for (var x = 0; x < w; x++)
            {
                var i = x * 3;
                dst[x] = (byte)(((row[i] * 77) + (row[i + 1] * 150) + (row[i + 2] * 29) + 128) >> 8);
            }

            return row;
        }, _ => { });
        return gray;
    }

    /// <summary>Returns tightly packed 8-bit B, G, R, A (stride <c>Width × 4</c>).</summary>
    /// <param name="image">The image.</param>
    /// <param name="premultiplied">Whether the result must be premultiplied (otherwise straight alpha).</param>
    /// <returns>The BGRA bytes.</returns>
    public static byte[] ToBgra32(ImageFrameBuffer image, bool premultiplied)
    {
        ArgumentNullException.ThrowIfNull(image);
        var w = image.Width;
        var h = image.Height;
        var bgra = new byte[checked((long)w * h * 4)];
        Parallel.For(0, h, () => new byte[w * 3], (y, _, row) =>
        {
            var src = image.GetRowReadOnly(y);
            var dst = bgra.AsSpan(y * w * 4, w * 4);
            if (image.Format == PixelFormatKind.Bgra8Premultiplied && premultiplied
                || image.Format == PixelFormatKind.Bgra8Straight && !premultiplied)
            {
                src[..(w * 4)].CopyTo(dst);
                return row;
            }

            ConvertRowToRgb(image.Format, src, row, w);
            for (var x = 0; x < w; x++)
            {
                var a = AlphaAt(image.Format, src, x);
                byte r = row[x * 3], g = row[(x * 3) + 1], b = row[(x * 3) + 2];
                if (premultiplied && a < 255)
                {
                    r = (byte)(((r * a) + 127) / 255);
                    g = (byte)(((g * a) + 127) / 255);
                    b = (byte)(((b * a) + 127) / 255);
                }

                dst[x * 4] = b;
                dst[(x * 4) + 1] = g;
                dst[(x * 4) + 2] = r;
                dst[(x * 4) + 3] = a;
            }

            return row;
        }, _ => { });
        return bgra;
    }

    /// <summary>Encodes a linear value with the sRGB transfer curve (clamped to [0, 1]).</summary>
    /// <param name="linear">The linear value.</param>
    /// <returns>The 8-bit sRGB value.</returns>
    public static byte LinearToSrgb8(float linear)
    {
        if (!(linear > 0))
        {
            return 0;
        }

        return linear >= 1 ? (byte)255 : LinearToSrgbLut[(int)(linear * (LinearLutSize - 1) + 0.5f)];
    }

    private static void ConvertRowToRgb(PixelFormatKind format, ReadOnlySpan<byte> src, Span<byte> dst, int width)
    {
        switch (format)
        {
            case PixelFormatKind.Bgra8Straight:
                for (var x = 0; x < width; x++)
                {
                    dst[x * 3] = src[(x * 4) + 2];
                    dst[(x * 3) + 1] = src[(x * 4) + 1];
                    dst[(x * 3) + 2] = src[x * 4];
                }

                break;
            case PixelFormatKind.Bgra8Premultiplied:
                for (var x = 0; x < width; x++)
                {
                    int a = src[(x * 4) + 3];
                    if (a == 255)
                    {
                        dst[x * 3] = src[(x * 4) + 2];
                        dst[(x * 3) + 1] = src[(x * 4) + 1];
                        dst[(x * 3) + 2] = src[x * 4];
                    }
                    else if (a == 0)
                    {
                        dst[x * 3] = dst[(x * 3) + 1] = dst[(x * 3) + 2] = 0;
                    }
                    else
                    {
                        dst[x * 3] = (byte)Math.Min(255, ((src[(x * 4) + 2] * 255) + (a / 2)) / a);
                        dst[(x * 3) + 1] = (byte)Math.Min(255, ((src[(x * 4) + 1] * 255) + (a / 2)) / a);
                        dst[(x * 3) + 2] = (byte)Math.Min(255, ((src[x * 4] * 255) + (a / 2)) / a);
                    }
                }

                break;
            case PixelFormatKind.Gray8:
                for (var x = 0; x < width; x++)
                {
                    dst[x * 3] = dst[(x * 3) + 1] = dst[(x * 3) + 2] = src[x];
                }

                break;
            case PixelFormatKind.Rgba16Straight:
                {
                    var values = MemoryMarshal.Cast<byte, ushort>(src[..(width * 8)]);
                    for (var x = 0; x < width; x++)
                    {
                        dst[x * 3] = SixteenBitPixels.ToByte(values[x * 4]);
                        dst[(x * 3) + 1] = SixteenBitPixels.ToByte(values[(x * 4) + 1]);
                        dst[(x * 3) + 2] = SixteenBitPixels.ToByte(values[(x * 4) + 2]);
                    }

                    break;
                }

            case PixelFormatKind.Gray16:
                {
                    var values = MemoryMarshal.Cast<byte, ushort>(src[..(width * 2)]);
                    for (var x = 0; x < width; x++)
                    {
                        dst[x * 3] = dst[(x * 3) + 1] = dst[(x * 3) + 2] = SixteenBitPixels.ToByte(values[x]);
                    }

                    break;
                }

            case PixelFormatKind.Rgba16Float:
                {
                    var halves = MemoryMarshal.Cast<byte, Half>(src[..(width * 8)]);
                    for (var x = 0; x < width; x++)
                    {
                        WriteFloatPixel(dst, x, (float)halves[x * 4], (float)halves[(x * 4) + 1], (float)halves[(x * 4) + 2], (float)halves[(x * 4) + 3]);
                    }

                    break;
                }

            case PixelFormatKind.Rgba32Float:
                {
                    var floats = MemoryMarshal.Cast<byte, float>(src[..(width * 16)]);
                    for (var x = 0; x < width; x++)
                    {
                        WriteFloatPixel(dst, x, floats[x * 4], floats[(x * 4) + 1], floats[(x * 4) + 2], floats[(x * 4) + 3]);
                    }

                    break;
                }

            default:
                throw new NotSupportedException($"Pixel format {format} is not supported.");
        }
    }

    private static void WriteFloatPixel(Span<byte> dst, int x, float r, float g, float b, float a)
    {
        if (a > 0 && a < 1)
        {
            r /= a;
            g /= a;
            b /= a;
        }
        else if (!(a > 0))
        {
            r = g = b = 0;
        }

        dst[x * 3] = LinearToSrgb8(r);
        dst[(x * 3) + 1] = LinearToSrgb8(g);
        dst[(x * 3) + 2] = LinearToSrgb8(b);
    }

    private static byte AlphaAt(PixelFormatKind format, ReadOnlySpan<byte> row, int x) => format switch
    {
        PixelFormatKind.Bgra8Premultiplied or PixelFormatKind.Bgra8Straight => row[(x * 4) + 3],
        PixelFormatKind.Rgba16Straight => SixteenBitPixels.ToByte(MemoryMarshal.Cast<byte, ushort>(row)[(x * 4) + 3]),
        PixelFormatKind.Rgba16Float => (byte)Math.Clamp((int)(((float)MemoryMarshal.Cast<byte, Half>(row)[(x * 4) + 3] * 255) + 0.5f), 0, 255),
        PixelFormatKind.Rgba32Float => (byte)Math.Clamp((int)((MemoryMarshal.Cast<byte, float>(row)[(x * 4) + 3] * 255) + 0.5f), 0, 255),
        _ => 255,
    };

    private static byte[] BuildLinearToSrgbLut()
    {
        var lut = new byte[LinearLutSize];
        for (var i = 0; i < LinearLutSize; i++)
        {
            var v = (double)i / (LinearLutSize - 1);
            var s = v <= 0.0031308 ? v * 12.92 : (1.055 * Math.Pow(v, 1 / 2.4)) - 0.055;
            lut[i] = (byte)Math.Clamp((int)Math.Round(s * 255), 0, 255);
        }

        return lut;
    }
}
