using System.Buffers.Binary;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;

namespace PreviewClone.App.Imaging;

/// <summary>
/// Reads pixels of any <see cref="PixelFormatKind"/> as linear light (integer formats are sRGB-decoded, float formats are
/// already linear scRGB) and makes small same-format copies for the Adjust Color histogram.
/// </summary>
internal static class PixelSampler
{
    /// <summary>Returns the straight-alpha linear colour of one pixel (coordinates are clamped to the buffer).</summary>
    /// <param name="buffer">The buffer.</param>
    /// <param name="x">The column.</param>
    /// <param name="y">The row.</param>
    /// <returns>The linear colour.</returns>
    public static LinearRgb ReadLinear(ImageFrameBuffer buffer, int x, int y)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        x = Math.Clamp(x, 0, buffer.Width - 1);
        y = Math.Clamp(y, 0, buffer.Height - 1);
        ReadOnlySpan<byte> p = buffer.GetPixel(x, y);
        switch (buffer.Format)
        {
            case PixelFormatKind.Bgra8Premultiplied:
            {
                var a = p[3] / 255.0;
                return a <= 0
                    ? LinearRgb.Black
                    : new LinearRgb(ColorSpaces.SrgbToLinear(Math.Min(1, p[2] / 255.0 / a)), ColorSpaces.SrgbToLinear(Math.Min(1, p[1] / 255.0 / a)), ColorSpaces.SrgbToLinear(Math.Min(1, p[0] / 255.0 / a)));
            }

            case PixelFormatKind.Bgra8Straight:
                return new LinearRgb(ColorSpaces.SrgbByteToLinear(p[2]), ColorSpaces.SrgbByteToLinear(p[1]), ColorSpaces.SrgbByteToLinear(p[0]));
            case PixelFormatKind.Gray8:
            {
                double v = ColorSpaces.SrgbByteToLinear(p[0]);
                return new LinearRgb(v, v, v);
            }

            case PixelFormatKind.Rgba16Straight:
                return new LinearRgb(ReadUInt16(p), ReadUInt16(p[2..]), ReadUInt16(p[4..]));
            case PixelFormatKind.Gray16:
            {
                var v = ReadUInt16(p);
                return new LinearRgb(v, v, v);
            }

            case PixelFormatKind.Rgba16Float:
            {
                var a = (double)BinaryPrimitives.ReadHalfLittleEndian(p[6..]);
                var scale = a > 0 ? 1 / a : 0;
                return new LinearRgb(
                    (double)BinaryPrimitives.ReadHalfLittleEndian(p) * scale,
                    (double)BinaryPrimitives.ReadHalfLittleEndian(p[2..]) * scale,
                    (double)BinaryPrimitives.ReadHalfLittleEndian(p[4..]) * scale);
            }

            case PixelFormatKind.Rgba32Float:
            {
                var a = (double)BinaryPrimitives.ReadSingleLittleEndian(p[12..]);
                var scale = a > 0 ? 1 / a : 0;
                return new LinearRgb(
                    BinaryPrimitives.ReadSingleLittleEndian(p) * scale,
                    BinaryPrimitives.ReadSingleLittleEndian(p[4..]) * scale,
                    BinaryPrimitives.ReadSingleLittleEndian(p[8..]) * scale);
            }

            default:
                throw new NotSupportedException($"Pixel format {buffer.Format} is not supported.");
        }
    }

    private static double ReadUInt16(ReadOnlySpan<byte> value) => SixteenBitPixels.ToLinear(BinaryPrimitives.ReadUInt16LittleEndian(value));

    /// <summary>Averages a square neighbourhood in linear light (the gray-point eyedropper's 5 × 5 sample).</summary>
    /// <param name="buffer">The buffer.</param>
    /// <param name="centerX">The centre column.</param>
    /// <param name="centerY">The centre row.</param>
    /// <param name="radius">The half size (2 = 5 × 5).</param>
    /// <returns>The mean colour.</returns>
    public static LinearRgb AverageLinear(ImageFrameBuffer buffer, int centerX, int centerY, int radius)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        ArgumentOutOfRangeException.ThrowIfNegative(radius);
        double r = 0, g = 0, b = 0;
        var count = 0;
        for (var y = centerY - radius; y <= centerY + radius; y++)
        {
            for (var x = centerX - radius; x <= centerX + radius; x++)
            {
                var c = ReadLinear(buffer, x, y);
                r += c.R;
                g += c.G;
                b += c.B;
                count++;
            }
        }

        return new LinearRgb(r / count, g / count, b / count);
    }

    /// <summary>
    /// Returns a nearest-neighbour copy of <paramref name="source"/> in the same format whose longer side is at most
    /// <paramref name="maxSide"/> (the source itself when it is already small enough).
    /// </summary>
    /// <param name="source">The source.</param>
    /// <param name="maxSide">The maximum side.</param>
    /// <returns>The copy.</returns>
    public static ImageFrameBuffer Downsample(ImageFrameBuffer source, int maxSide)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSide, 1);
        var scale = (double)maxSide / Math.Max(source.Width, source.Height);
        if (scale >= 1)
        {
            return source;
        }

        var w = Math.Max(1, (int)Math.Round(source.Width * scale));
        var h = Math.Max(1, (int)Math.Round(source.Height * scale));
        var result = ImageFrameBuffer.Create(w, h, source.Format, source.DpiX, source.DpiY);
        var bpp = source.BytesPerPixel;
        for (var y = 0; y < h; y++)
        {
            var sy = Math.Min(source.Height - 1, (int)((y + 0.5) * source.Height / h));
            var srcRow = source.GetRowReadOnly(sy);
            var dstRow = result.GetRow(y);
            for (var x = 0; x < w; x++)
            {
                var sx = Math.Min(source.Width - 1, (int)((x + 0.5) * source.Width / w));
                srcRow.Slice(sx * bpp, bpp).CopyTo(dstRow.Slice(x * bpp, bpp));
            }
        }

        return result;
    }
}
