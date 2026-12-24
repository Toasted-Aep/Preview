using System.Runtime.InteropServices;
using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Color;

/// <summary>
/// Turns frames of any format into <see cref="PixelFormatKind.Bgra8Premultiplied"/> for display. Thumbnails are made row by row:
/// the 8-bit colour copy of a large 16-bit gray scan is twice as large as the scan and may be over <see cref="ImageBufferLimit"/>.
/// </summary>
public static class DisplayPixels
{
    /// <summary>Converts one row to <see cref="PixelFormatKind.Bgra8Premultiplied"/>. Floating-point values are clamped to [0, 1] and sRGB-encoded.</summary>
    /// <param name="source">The frame.</param>
    /// <param name="y">The row.</param>
    /// <param name="bgra">Receives 4 bytes per pixel.</param>
    /// <exception cref="ArgumentNullException"><paramref name="source"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="bgra"/> is too short.</exception>
    public static void ReadRow(ImageFrameBuffer source, int y, Span<byte> bgra)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (bgra.Length < (long)source.Width * 4)
        {
            throw new ArgumentException("The row does not fit.", nameof(bgra));
        }

        bgra = bgra[..(source.Width * 4)];
        var row = source.GetRowReadOnly(y);
        switch (source.Format)
        {
            case PixelFormatKind.Bgra8Premultiplied:
                row[..bgra.Length].CopyTo(bgra);
                break;
            case PixelFormatKind.Bgra8Straight:
                for (var i = 0; i < bgra.Length; i += 4)
                {
                    var a = row[i + 3];
                    bgra[i] = (byte)(((row[i] * a) + 127) / 255);
                    bgra[i + 1] = (byte)(((row[i + 1] * a) + 127) / 255);
                    bgra[i + 2] = (byte)(((row[i + 2] * a) + 127) / 255);
                    bgra[i + 3] = a;
                }

                break;
            case PixelFormatKind.Gray8:
                for (int x = 0, i = 0; i < bgra.Length; x++, i += 4)
                {
                    bgra[i] = bgra[i + 1] = bgra[i + 2] = row[x];
                    bgra[i + 3] = 255;
                }

                break;
            case PixelFormatKind.Gray16:
                var grays = MemoryMarshal.Cast<byte, ushort>(row);
                for (int x = 0, i = 0; i < bgra.Length; x++, i += 4)
                {
                    bgra[i] = bgra[i + 1] = bgra[i + 2] = SixteenBitPixels.ToByte(grays[x]);
                    bgra[i + 3] = 255;
                }

                break;
            case PixelFormatKind.Rgba16Straight:
                SixteenBitPixels.NarrowRow(row, bgra);
                break;
            case PixelFormatKind.Rgba16Float:
                var halves = MemoryMarshal.Cast<byte, Half>(row);
                for (var i = 0; i < bgra.Length; i += 4)
                {
                    WriteFloatPixel(bgra[i..], (float)halves[i], (float)halves[i + 1], (float)halves[i + 2], (float)halves[i + 3]);
                }

                break;
            case PixelFormatKind.Rgba32Float:
                var floats = MemoryMarshal.Cast<byte, float>(row);
                for (var i = 0; i < bgra.Length; i += 4)
                {
                    WriteFloatPixel(bgra[i..], floats[i], floats[i + 1], floats[i + 2], floats[i + 3]);
                }

                break;
            default:
                throw new NotSupportedException($"Pixel format {source.Format} is not supported.");
        }
    }

    /// <summary>
    /// Scales a frame down so that it fits <paramref name="maxSide"/> (every pixel is the mean of those it covers) and converts it to
    /// <see cref="PixelFormatKind.Bgra8Premultiplied"/>. Needs memory for the result and a few rows only, whatever the size of the frame.
    /// </summary>
    /// <param name="source">The frame, in any format.</param>
    /// <param name="maxSide">The largest width and height in pixels.</param>
    /// <returns>A new frame, also when no scaling is needed.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="source"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxSide"/> is less than 1.</exception>
    public static ImageFrameBuffer CreateThumbnail(ImageFrameBuffer source, int maxSide)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSide, 1);
        var scale = Math.Min(1.0, (double)maxSide / Math.Max(source.Width, source.Height));
        var width = Math.Max(1, (int)Math.Round(source.Width * scale));
        var height = Math.Max(1, (int)Math.Round(source.Height * scale));
        var isScaled = width != source.Width || height != source.Height;
        var result = isScaled
            ? ImageFrameBuffer.Create(width, height, PixelFormatKind.Bgra8Premultiplied)
            : ImageFrameBuffer.Create(width, height, PixelFormatKind.Bgra8Premultiplied, source.DpiX, source.DpiY);
        Parallel.For(
            0,
            height,
            () => (Row: new byte[source.Width * 4L], Sums: new long[width * 4]),
            (y, _, buffers) =>
            {
                if (isScaled)
                {
                    AverageRows(source, y, result, buffers.Row, buffers.Sums);
                }
                else
                {
                    ReadRow(source, y, result.GetRow(y));
                }

                return buffers;
            },
            _ => { });
        return result;
    }

    private static void AverageRows(ImageFrameBuffer source, int y, ImageFrameBuffer result, byte[] row, long[] sums)
    {
        Array.Clear(sums);
        var top = (int)((long)y * source.Height / result.Height);
        var bottom = Math.Max(top + 1, (int)((long)(y + 1) * source.Height / result.Height));
        for (var sourceY = top; sourceY < bottom; sourceY++)
        {
            ReadRow(source, sourceY, row);
            for (var x = 0; x < result.Width; x++)
            {
                var (left, right) = Columns(x);
                for (var i = left * 4; i < right * 4; i += 4)
                {
                    sums[x * 4] += row[i];
                    sums[(x * 4) + 1] += row[i + 1];
                    sums[(x * 4) + 2] += row[i + 2];
                    sums[(x * 4) + 3] += row[i + 3];
                }
            }
        }

        var target = result.GetRow(y);
        for (var x = 0; x < result.Width; x++)
        {
            var (left, right) = Columns(x);
            var count = (long)(right - left) * (bottom - top);
            for (var c = x * 4; c < (x * 4) + 4; c++)
            {
                target[c] = (byte)(sums[c] / count);
            }
        }

        (int Left, int Right) Columns(int x)
        {
            var left = (int)((long)x * source.Width / result.Width);
            return (left, Math.Max(left + 1, (int)((long)(x + 1) * source.Width / result.Width)));
        }
    }

    /// <summary>Floating-point formats are linear and premultiplied.</summary>
    private static void WriteFloatPixel(Span<byte> bgra, float r, float g, float b, float a)
    {
        a = Math.Clamp(float.IsNaN(a) ? 1f : a, 0f, 1f);
        bgra[0] = ToSrgbByte(b, a);
        bgra[1] = ToSrgbByte(g, a);
        bgra[2] = ToSrgbByte(r, a);
        bgra[3] = (byte)MathF.Round(a * 255f);
    }

    private static byte ToSrgbByte(float premultipliedLinear, float alpha)
    {
        if (alpha <= 0f || float.IsNaN(premultipliedLinear))
        {
            return 0;
        }

        var linear = Math.Clamp(premultipliedLinear / alpha, 0f, 1f);
        var srgb = linear <= 0.0031308f ? linear * 12.92f : (1.055f * MathF.Pow(linear, 1f / 2.4f)) - 0.055f;
        return (byte)MathF.Round(srgb * alpha * 255f);
    }
}
